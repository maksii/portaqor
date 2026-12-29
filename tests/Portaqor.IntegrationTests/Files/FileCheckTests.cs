using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Checks that belong to one registration, in the whole product.</summary>
public sealed class FileCheckTests(PostgresFixture postgres)
{
    private const string Refusal = "This file is not an order.";

    private readonly ConcurrentQueue<string> _steps = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Import(Guid RecordId);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_files_of_the_registration_are_checked_after_the_scanner_and_before_anything_else(bool isScanned)
    {
        await using var world = await StartAsync(isScanned);

        foreach (var path in (string[])["jobs/order.import", "operations/order.read", "operations/order.files.upload"])
        {
            var refused = await SendAsync(world, path, "picture");
            Assert.Equal((400, "invalid"), (refused.Status, refused.Code));
            Assert.Equal(Refusal, refused.Json.GetProperty("errors").GetProperty("file")[0].GetString());
            Assert.Equal(isScanned ? ["scan", "check"] : ["check"], Steps());
        }

        // Neither a job nor a note nor a temporary file was made.
        Assert.Equal((0L, 0), (await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"), world.Dataverse.Rows("annotation").Count));
        await NothingIsLeftAsync(world);

        // The same file is right for its neighbours.
        foreach (var path in (string[])["jobs/picture.import", "operations/case.files.upload"])
        {
            Assert.InRange((await SendAsync(world, path, "picture")).Status, 200, 202);
            Assert.DoesNotContain("check", Steps());
        }

        foreach (var path in (string[])["jobs/order.import", "operations/order.read", "operations/order.files.upload"])
        {
            Assert.InRange((await SendAsync(world, path, "order 1")).Status, 200, 202);
            Assert.Equal(isScanned ? ["scan", "check"] : ["check"], Steps().Take(isScanned ? 2 : 1));
        }

        await Eventually.PassesAsync(async () => Assert.Equal(2L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")), TimeSpan.FromSeconds(30));
        await NothingIsLeftAsync(world);
    }

    [Theory]
    [InlineData("blocked scanner", 503)]
    [InlineData("scanner refusal", 415)]
    public async Task A_scanner_must_finish_and_allow_the_file_before_its_own_check(string content, int status)
    {
        await using var world = await StartAsync(isScanned: true, ("Files:Scan", "00:00:01"));

        var refused = await SendAsync(world, "jobs/order.import", content);

        Assert.Equal(status, refused.Status);
        Assert.Equal(["scan"], Steps());
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
        await NothingIsLeftAsync(world);
    }

    [Fact]
    public async Task Each_upload_can_require_a_scan_hide_its_refusal_and_shorten_its_deadlines()
    {
        await using var world = await StartAsync(isScanned: true);
        var refused = await SendAsync(world, "operations/orders.private.upload", "picture");
        Assert.Equal(400, refused.Status);
        Assert.DoesNotContain(Refusal, refused.Text, StringComparison.Ordinal);
        Assert.Equal(["scan", "check"], Steps());
        Assert.Equal(503, (await SendAsync(world, "operations/orders.private.upload", "blocked scanner")).Status);
        Assert.Equal(["scan"], Steps());
        Assert.Equal(503, (await SendAsync(world, "operations/orders.private.upload", "hangs")).Status);
        await NothingIsLeftAsync(world);
    }

    [Fact]
    public async Task A_job_that_a_handler_starts_has_its_own_check()
    {
        await using var world = await StartAsync(isScanned: false);

        var refused = await SendAsync(world, "operations/order.forward", "picture");
        Assert.Equal((400, "invalid"), (refused.Status, refused.Code));
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));

        Assert.Equal(200, (await SendAsync(world, "operations/order.forward", "order 1")).Status);
        Assert.Equal(1L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
        await NothingIsLeftAsync(world);
    }

    [Theory]
    [InlineData("breaks", 500, "failed")]
    [InlineData("hangs", 503, "unavailable")]
    [InlineData("blocks", 503, "unavailable")]
    public async Task A_check_that_gives_no_answer_accepts_nothing(string content, int status, string code)
    {
        await using var world = await StartAsync(isScanned: false, ("Files:Scan", "00:00:01"));

        var refused = await SendAsync(world, "jobs/order.import", content);

        Assert.Equal((status, code), (refused.Status, refused.Code));
        Assert.Equal(0L, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job"));
        await NothingIsLeftAsync(world);
    }

    private List<string> Steps()
    {
        var steps = new List<string>();
        while (_steps.TryDequeue(out var step)) steps.Add(step);
        return steps;
    }

    private Task<NoteWorld> StartAsync(bool isScanned, params (string Key, string Value)[] settings) => NoteWorld.StartAsync(
        postgres,
        scanner: isScanned ? new TestScanner(async (file, _) =>
        {
            _steps.Enqueue("scan");
            if (file.Name == "blocked.txt")
            {
                Thread.Sleep(TimeSpan.FromSeconds(3));
                return true;
            }

            return Encoding.UTF8.GetString(await TestContent.ReadAsync(file)) != "scanner refusal";
        }) : null,
        services: services => services.AddSingleton(_steps),
        register: p =>
        {
            p.Job<Import, None>("order.import").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages()
                .AcceptsFile(1, ".txt").ChecksFile<IsOrder>().Handle(ReadAsync);
            p.Job<Import, None>("picture.import").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages()
                .AcceptsFile(1, ".txt").Handle(ReadAsync);
            p.Operation<Import, None>("order.read").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline())
                .ChecksFile<IsOrder>().AcceptsFile(1, ".txt").Handle(async (context, _, _) =>
                {
                    Assert.StartsWith("order", Encoding.UTF8.GetString(await TestContent.ReadAsync(context.File)), StringComparison.Ordinal);
                    return None.Value;
                });
            // It accepts what the job behind it does not.
            p.Operation<Import, None>("order.forward").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).AcceptsFile(1, ".txt").Handle(async (context, input, cancel) =>
            {
                await context.Jobs.StartAsync("order.import", input, context.File, cancel);
                return None.Value;
            });
            if (isScanned) p.Files("orders.private", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.Upload)
                .Accepts(1, ".txt").ChecksFile<IsOrder>().InspectFiles(new FileInspection
                {
                    RequireScanner = true,
                    ScanTimeout = TimeSpan.FromSeconds(1),
                    CheckTimeout = TimeSpan.FromSeconds(1),
                    HideCheckMessage = true,
                });
            p.Files("order.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(1, ".txt").ChecksFile<IsOrder>();
        },
        settings: settings);

    private static async Task<None> ReadAsync(JobContext context, Import input, CancellationToken cancellationToken)
    {
        Assert.NotEmpty(await TestContent.ReadAsync(context.File));
        return None.Value;
    }

    private static async Task<PageAnswer> SendAsync(NoteWorld world, string path, string content)
    {
        using var body = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        using var form = NoteWorld.Form(new { recordId = world.Case }, content == "blocked scanner" ? "blocked.txt" : "order.txt", body);
        return await PageAnswer.ReadAsync(await world.PostAsync(path, world.Ada, form));
    }

    private static Task NothingIsLeftAsync(NoteWorld world) => Eventually.PassesAsync(
        async () => Assert.Equal((0L, 0L), (await world.QueryAsync<long>("SELECT count(*) FROM portaqor.temporary_file"), await world.QueryAsync<long>(TestFiles.UsedSlots))), TimeSpan.FromSeconds(20));

    private sealed class IsOrder(ConcurrentQueue<string> steps) : IFileCheck
    {
        public async Task<string?> FindProblemAsync(IncomingFile file, CancellationToken cancellationToken)
        {
            var text = Encoding.UTF8.GetString(await TestContent.ReadAsync(file));
            steps.Enqueue("check");
            if (text is "breaks") throw new FormatException("broken");
            if (text is "hangs") await Task.Delay(Timeout.Infinite, CancellationToken.None);
            if (text is "blocks") Thread.Sleep(TimeSpan.FromSeconds(3));
            return text.StartsWith("order", StringComparison.Ordinal) ? null : Refusal;
        }
    }
}
