using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Files;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Jobs that a page starts with a file, in the whole product: from the request to the moment when nothing of the file is left.</summary>
[Collection(nameof(CrashTests))]
public sealed class FileJobTests(PostgresFixture postgres)
{
    /// <summary>After an attempt a file goes at once. After a cancellation between two attempts the sweep takes it, every ten seconds.</summary>
    private static readonly TimeSpan Sweep = TimeSpan.FromSeconds(20);

    private readonly ConcurrentQueue<string> _hashes = new();
    private readonly ConcurrentQueue<string> _problems = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Import(Guid RecordId, string Way);

    public sealed record Approval(bool Accepted);

    /// <summary>Reads the file, and then ends in the way that the page asked for.</summary>
    private void Register(PortaqorBuilder p) => p.Job<Import, None>("case.import").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages()
        .AcceptsFile(2, ".pdf").AtMost(1).Attempts(2).Input<Approval>("approval").Handle(async (context, input, cancellationToken) =>
        {
            await using (var content = await context.File.OpenReadAsync(cancellationToken)) _hashes.Enqueue(Convert.ToHexString(await SHA256.HashDataAsync(content, cancellationToken)));
            switch (input.Way)
            {
                case "fails": throw new PermanentJobException("The file has no rows.");
                case "breaks" or "breaks once" when context.Attempt == 1 || input.Way == "breaks": throw new InvalidOperationException("broken");
                case "waits": await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancellationToken); break;
                case "hangs": await Task.Delay(Timeout.Infinite, cancellationToken); break;
            }

            return None.Value;
        });

    /// <summary>Copies the file in a step, gives it up, and goes on without it.</summary>
    private void RegisterRelease(PortaqorBuilder p) => p.Job<Import, None>("case.import").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages()
        .AcceptsFile(2, ".pdf").Attempts(3).Input<Approval>("approval").Handle(async (context, input, cancellationToken) =>
        {
            await context.StepAsync("copy", async (_, stop) =>
            {
                await using (var content = await context.File.OpenReadAsync(stop)) _hashes.Enqueue(Convert.ToHexString(await SHA256.HashDataAsync(content, stop)));
                await context.ReleaseFileAsync(stop);
                // It counts only with the step.
                if (input.Way == "breaks in the step" && context.Attempt == 1) throw new InvalidOperationException("broken");
                return context.File.Name;
            }, cancellationToken);
            await context.ReleaseFileAsync(cancellationToken);
            _problems.Enqueue(Assert.Throws<InvalidOperationException>(() => context.File).Message);
            if (input.Way == "fails after it" && context.Attempt == 1) throw new PermanentJobException("The archive is closed.");
            if (input.Way == "breaks after it" && context.Attempt == 1) throw new InvalidOperationException("broken");
            await context.WaitForAsync<Approval>("approval", TimeSpan.FromDays(3), cancellationToken);
            return None.Value;
        });

    [Fact]
    public async Task Two_uploads_with_the_same_key_keep_their_own_input_and_run_in_order()
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var world = await NoteWorld.StartAsync(postgres, register: p => p.Job<Import, None>("case.import")
            .OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages().AcceptsFile(2, ".pdf")
            .Exclusive("case", input => input.RecordId, WhenBusy.Queue).Handle(async (context, input, stop) =>
            {
                await using var content = await context.File.OpenReadAsync(stop);
                _hashes.Enqueue(input.Way + Convert.ToHexString(await SHA256.HashDataAsync(content, stop)));
                if (input.Way == "first") await go.Task.WaitAsync(stop);
                return None.Value;
            }));
        var a = TestContent.Pdf(60_000);
        var b = TestContent.Pdf(90_000);
        var first = await StartJobAsync(world, "first", a);
        var second = await StartJobAsync(world, "second", b);
        Assert.NotEqual(first, second);
        await Eventually.TrueAsync(() => !_hashes.IsEmpty);
        Assert.Equal("queued", (await JobAsync(world, second)).GetProperty("state").GetString());
        go.SetResult();
        await WaitAsync(world, first, "succeeded");
        await WaitAsync(world, second, "succeeded");
        Assert.Equal(["first" + Convert.ToHexString(SHA256.HashData(a)), "second" + Convert.ToHexString(SHA256.HashData(b))], _hashes);
        await NothingIsLeftAsync(world, Sweep);
    }

    [Theory]
    [InlineData("waits", 1)]
    [InlineData("breaks in the step", 2)]
    [InlineData("breaks after it", 1)]
    [InlineData("fails after it", 1)]
    public async Task A_job_that_released_its_file_goes_on_without_it(string way, int reads)
    {
        await using var world = await NoteWorld.StartAsync(postgres, register: RegisterRelease);
        var content = TestContent.Pdf(700_000);
        var job = await StartJobAsync(world, way, content);
        if (way == "fails after it")
        {
            // As the staff page does it.
            await WaitAsync(world, job, "failed");
            await NothingIsLeftAsync(world, Sweep);
            Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job WHERE file_id IS NULL"));
            var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
            world.Product.Services.GetRequiredService<IJobControl>().Retry(work, job, "staff:1");
            await work.CommitAsync(Token);
        }
        else if (way != "waits")
        {
            await HoldRetryAsync(world);
            if (way == "breaks in the step") Assert.Equal((1, 1), await LeftAsync(world));
            else await NothingIsLeftAsync(world, Sweep);
            await HurryAsync(world);
        }

        await WaitAsync(world, job, "waiting");
        await NothingIsLeftAsync(world, Sweep);
        Assert.Equal(3.0, await world.QueryAsync<double>("SELECT (extract(epoch FROM wait_deadline - now()) / 86400)::float8 FROM portaqor.job"), 0.01);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE kind = 'file_released'"));

        using var response = await world.PostAsync($"jobs/{job:D}/input", world.Ada, NoteWorld.Json(new { name = "approval", value = new Approval(true) }));
        Assert.True(response.IsSuccessStatusCode, (await PageAnswer.ReadAsync(response)).Text);
        await WaitAsync(world, job, "succeeded");
        Assert.Equal(Enumerable.Repeat(Convert.ToHexString(SHA256.HashData(content)), reads), _hashes);
        Assert.All(_problems, problem => Assert.Contains("has released its file", problem, StringComparison.Ordinal));
    }

    private Task<NoteWorld> StartAsync(string? database = null) => NoteWorld.StartAsync(postgres, register: Register, database: database);

    [Theory]
    [InlineData("succeeds", "succeeded")]
    [InlineData("fails", "failed")]
    [InlineData("breaks", "failed")]
    public async Task The_file_is_gone_with_the_end_of_its_job(string way, string state)
    {
        await using var world = await StartAsync();
        var content = TestContent.Pdf(700_000);
        var job = await StartJobAsync(world, way, content);
        if (way == "breaks")
        {
            // The file waits for the next attempt.
            await HoldRetryAsync(world);
            Assert.Equal((1, 1), await LeftAsync(world));
            await HurryAsync(world);
        }

        await WaitAsync(world, job, state);

        // Sooner than the sweep.
        await NothingIsLeftAsync(world, TimeSpan.FromSeconds(4));
        Assert.All(_hashes, hash => Assert.Equal(Convert.ToHexString(SHA256.HashData(content)), hash));
        Assert.Equal(way == "breaks" ? 2 : 1, _hashes.Count);
    }

    [Fact]
    public async Task The_file_is_gone_with_a_cancelled_job()
    {
        await using var world = await StartAsync();
        var waiting = await StartJobAsync(world, "waits");
        await WaitAsync(world, waiting, "waiting");
        var running = await StartJobAsync(world, "hangs");
        await WaitAsync(world, running, "running");
        await Eventually.TrueAsync(() => _hashes.Count == 2);
        // Only one of them runs at a time.
        var queued = await StartJobAsync(world, "succeeds");
        Assert.Equal("queued", (await JobAsync(world, queued)).GetProperty("state").GetString());
        Assert.Equal((3, 3), await LeftAsync(world));

        foreach (var (job, left) in ((Guid, int)[])[(queued, 2), (waiting, 1), (running, 0)])
        {
            using var response = await world.PostAsync($"jobs/{job:D}/cancel", world.Ada, NoteWorld.Json(new { }));
            Assert.True(response.IsSuccessStatusCode, (await PageAnswer.ReadAsync(response)).Text);
            await WaitAsync(world, job, "cancelled");
            await Eventually.TrueAsync(async () => await LeftAsync(world) == (left, left), Sweep);
        }

        await NothingIsLeftAsync(world);
        Assert.Equal(2, _hashes.Count);
    }

    [Theory]
    [InlineData("breaks once", "queued")]
    [InlineData("waits", "waiting")]
    public async Task A_job_whose_file_is_too_old_asks_for_it_again(string way, string state)
    {
        await using var world = await StartAsync();
        var job = await StartJobAsync(world, way);
        await (state == "queued" ? HoldRetryAsync(world) : WaitAsync(world, job, state));
        Assert.Equal(24.0, await world.QueryAsync<double>("SELECT (extract(epoch FROM delete_after - created_at) / 3600)::float8 FROM portaqor.temporary_file"), 0.01);

        await world.QueryAsync<Guid>("UPDATE portaqor.temporary_file SET delete_after = now() RETURNING id");
        await world.Product.Services.GetRequiredService<TemporaryFiles>().SweepAsync(Token);
        await NothingIsLeftAsync(world);
        if (state == "queued") await HurryAsync(world);
        else
        {
            using var response = await world.PostAsync($"jobs/{job:D}/input", world.Ada, NoteWorld.Json(new { name = "approval", value = new Approval(true) }));
            Assert.True(response.IsSuccessStatusCode, (await PageAnswer.ReadAsync(response)).Text);
        }

        await AsksAgainAsync(world, job);
    }

    /// <summary>The content is in tables that a crash of PostgreSQL empties. With a server of its own that keeps what it has confirmed.</summary>
    [Fact]
    public async Task A_crash_of_PostgreSQL_ends_the_job_and_a_restart_does_not()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        await using var server = await PostgresServer.StartAsync("files-job", durable: true);
        await using var world = await StartAsync(await Schema.CreateDatabaseAsync(server));
        // Otherwise the server creates all tables again after the crash. This writes no content of files.
        await world.QueryAsync<object>("CHECKPOINT; SELECT 1");
        var content = TestContent.Pdf(700_000);
        foreach (var isCrash in (bool[])[false, true])
        {
            _hashes.Clear();
            var job = await StartJobAsync(world, "breaks once", content);
            await HoldRetryAsync(world);
            await (isCrash ? server.KillAsync() : server.StopAsync());
            await server.StartAgainAsync();
            await HurryAsync(world);

            if (isCrash) await AsksAgainAsync(world, job);
            else await WaitAsync(world, job, "succeeded");
            Assert.Equal(Enumerable.Repeat(Convert.ToHexString(SHA256.HashData(content)), isCrash ? 1 : 2), _hashes);
            await NothingIsLeftAsync(world);
        }
    }

    private static async Task<Guid> StartJobAsync(NoteWorld world, string way, byte[]? content = null)
    {
        using var response = await world.PostAsync("jobs/case.import", world.Ada, NoteWorld.Form(new { recordId = world.Case, way }, "Rows.pdf", new ByteArrayContent(content ?? TestContent.Pdf(700_000))));
        var answer = await PageAnswer.ReadAsync(response);
        Assert.True(answer.Status == 202, answer.Text + world.Product.Logs);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The job as the page sees it.</summary>
    private static async Task<JsonElement> JobAsync(NoteWorld world, Guid job)
    {
        using var client = world.Product.Client(world.Ada);
        using var response = await client.GetAsync(new Uri($"/v1/customers/jobs/{job:D}", UriKind.Relative), Token);
        var answer = await PageAnswer.ReadAsync(response);
        Assert.True(answer.Status == 200, answer.Text);
        return answer.Json;
    }

    private static async Task WaitAsync(NoteWorld world, Guid job, string state)
    {
        await Eventually.PassesAsync(async () => Assert.Equal(state, await world.QueryAsync<string>($"SELECT state FROM portaqor.job WHERE id = '{job}'")));
        Assert.Equal(state, (await JobAsync(world, job)).GetProperty("state").GetString());
    }

    private static async Task AsksAgainAsync(NoteWorld world, Guid job)
    {
        await WaitAsync(world, job, "failed");
        Assert.Equal("file_gone", (await JobAsync(world, job)).GetProperty("reason").GetString());
        Assert.Equal("The file is no longer available. Please upload the file again.", (await JobAsync(world, job)).GetProperty("message").GetString());
    }

    /// <summary>Waits for the first failure and holds the second attempt, or on a slow machine it comes before the test has done its part.</summary>
    private static Task HoldRetryAsync(NoteWorld world) => Eventually.PassesAsync(
        () => world.QueryAsync<Guid>("UPDATE portaqor.job SET run_after = now() + interval '1 hour' WHERE state = 'queued' AND failures = 1 RETURNING id"));

    private static Task HurryAsync(NoteWorld world) => Eventually.PassesAsync(() => world.QueryAsync<Guid>("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued' RETURNING id"));

    private static async Task<(long Rows, long Slots)> LeftAsync(NoteWorld world) =>
        (await world.QueryAsync<long>("SELECT count(*) FROM portaqor.temporary_file"), await world.QueryAsync<long>(TestFiles.UsedSlots));

    private static Task NothingIsLeftAsync(NoteWorld world, TimeSpan? within = null) => Eventually.PassesAsync(
        async () => Assert.Equal((0L, 0L, 0L), (await world.QueryAsync<long>("SELECT count(*) FROM portaqor.temporary_file"), await world.QueryAsync<long>(TestFiles.UsedSlots), await world.QueryAsync<long>(TestFiles.ContentBytes))),
        within ?? Sweep);
}
