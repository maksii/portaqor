using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Npgsql;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.Outages;

/// <summary>Each starts a PostgreSQL of its own and breaks it, so no two of them run at the same time.</summary>
[CollectionDefinition(nameof(DatabaseOutageTests), DisableParallelization = true)]
public sealed class BreaksItsServer;

/// <summary>PostgreSQL takes no writes, has no space, no connections, or answers slowly or not at all.</summary>
[Collection(nameof(DatabaseOutageTests))]
public sealed class DatabaseOutageTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// Both dependencies away and back, eight times, with calls and an open page each time. A leak of what one call holds would grow the memory by
    /// far more than the bound, and a lost place of the Dataverse budget or a connection would be counted.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Outages_one_after_another_leave_no_memory_and_no_connections_behind()
    {
        var direct = await Schema.CreateDatabaseAsync(await postgres.ServerAsync());
        // Let Npgsql prune returned connections during the test. A checked-out connection survives idle pruning.
        var target = new NpgsqlConnectionStringBuilder(direct) { ConnectionIdleLifetime = 1, ConnectionPruningInterval = 1 };
        await using var cut = new CutConnection(target.Port);
        target.Port = cut.Port;
        var settings = OutageDesk.ManyCalls();
        settings["Test:Database"] = direct;
        await using var world = await StartAsync(postgres, new DeskOptions { Database = target.ConnectionString, Settings = settings });
        var second = await world.AddInstanceAsync();
        Product[] both = [world.First, second];
        List<(long Heap, long Connections)> after = [];
        const int cycles = 8;
        for (var cycle = 1; cycle <= cycles; cycle++)
        {
            await using (await world.OpenAsync(Ada, cases: [OfAda], on: second))
            {
                world.Dataverse.Available = false;
                await CallAsync(503);
                world.Dataverse.Available = true;
                await WorksAsync();
                cut.IsDown = true;
                await CallAsync(503);
                // A slow last recovery makes background work overlap and can leave more idle connections than before.
                if (cycle == cycles) cut.Delay = TimeSpan.FromMilliseconds(25);
                cut.IsDown = false;
                await WorksAsync();
                cut.Delay = TimeSpan.Zero;
            }

            await Eventually.TrueAsync(() => both.All(instance => instance.Services.GetServices<IDependencyHealth>().SelectMany(health => health.Usage)
                .Where(number => number.Key.EndsWith(".running", StringComparison.Ordinal) || number.Key.EndsWith(".waiting", StringComparison.Ordinal))
                .All(number => number.Value == 0)), what: "every place of the Dataverse budget is free");
            world.ForgetRecords();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var heap = GC.GetTotalMemory(forceFullCollection: true);
            // Every client connection except our observer and the two LISTEN sessions
            // must close. A worker may have opened a new one by the time we count.
            var backends = await world.ScalarAsync<int[]>("""
                SELECT ARRAY(SELECT pid FROM pg_stat_activity WHERE datname = current_database()
                    AND backend_type = 'client backend' AND pid <> pg_backend_pid() AND application_name <> 'Portaqor listener')
                """);
            Assert.NotNull(backends);
            await Eventually.TrueAsync(() => world.ScalarAsync<bool>("SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid = ANY($1))", backends),
                what: $"all {backends.Length} connections used in cycle {cycle} to leave the pools");
            after.Add((heap, await world.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database()")));
            TestContext.Current.TestOutputHelper!.WriteLine($"Cycle {cycle}: {after[^1].Heap / 1024 / 1024} MB, {backends.Length} connections released, {after[^1].Connections} open.");
        }

        // The first cycle fills pools and caches, and the first ones can still hold what tests before this one left.
        Assert.InRange(after[^1].Heap - after[1..5].Min(cycle => cycle.Heap), long.MinValue, 20 * 1024 * 1024);
        Assert.InRange(after[^1].Connections, 1, after[1].Connections + 4);

        Task CallAsync(int status) => Task.WhenAll(Enumerable.Range(0, 100).Select(async number =>
        {
            var answer = await world.CreateCaseAsync($"away {number}", both[number % 2]);
            Assert.Equal(status, answer.Status);
        }));

        async Task WorksAsync()
        {
            foreach (var instance in both)
            {
                await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.ReadCaseAsync(instance)).Status), TimeSpan.FromMinutes(1));
                await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.CreateCaseAsync("back", instance)).Status), TimeSpan.FromMinutes(1));
            }
        }
    }

    /// <summary>A managed server whose storage is full goes read-only: every write is refused with 25006, and reads work.</summary>
    [Fact]
    public async Task A_database_that_takes_no_writes_is_an_outage_and_nothing_accepted_is_lost()
    {
        await using var server = await ServerAsync("outage-ro");
        var database = await Schema.CreateDatabaseAsync(server);
        await using var world = await StartAsync(postgres, new DeskOptions { Database = database, Settings = OutageDesk.ManyCalls() });
        var second = await world.AddInstanceAsync();
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-6001;1.50"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");

        await ReadOnlyAsync(server, true);
        // The open connections hear of the new setting with their next statement.
        await Task.Delay(500, Token);
        var first = await world.CreateCaseAsync("refused");
        Assert.True(first.Outcome == "503 unavailable", first.Text + string.Join('\n', world.First.Logs.Entries.Where(entry => entry.Contains(first.Reference ?? "-", StringComparison.Ordinal))));
        foreach (var instance in (Product[])[world.First, second])
        {
            Assert.Equal(200, (await world.ReadCaseAsync(instance)).Status);
            var write = await world.CreateCaseAsync("While nothing is written", instance);
            Assert.Equal(("503 unavailable", true), (write.Outcome, write.RetryAfter is not null));
            Assert.Equal("503 unavailable", (await world.AskStatusAsync(instance)).Outcome);
            Assert.Equal((503, true), await world.ShipAsync("SO-6002", instance));
            var (status, body) = await OutageDesk.HealthAsync(instance);
            Assert.Equal((503, """{"dataverse":"available","postgresql":"unavailable"}"""), (status, body));
            Assert.Equal(200, (await OutageDesk.HealthAsync(instance, "ready")).Status);
        }

        Assert.DoesNotContain(world.Dataverse.Rows("smp_case"), row => (string?)row["smp_title"] == "While nothing is written");
        Assert.Equal("503 unavailable", (await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } })).Outcome);

        await ReadOnlyAsync(server, false);
        var watch = Stopwatch.StartNew();
        await Eventually.PassesAsync(async () => Assert.Equal((202, false), await world.ShipAsync("SO-6002")), TimeSpan.FromMinutes(1));
        await world.ShippedAsync("SO-6002", TimeSpan.FromMinutes(1));
        Assert.Equal(200, (await world.CreateCaseAsync("Written again", second)).Status);
        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        Assert.True(approved.Status < 300, approved.Text);
        await world.WaitForJobAsync(Ada, job, "succeeded");
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"{watch.Elapsed}");
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0"));
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await OutageDesk.HealthAsync(world.First)).Status));
    }

    /// <summary>A disk that fills up: PostgreSQL still answers, and refuses with 53100 whatever needs a new page.</summary>
    [Fact]
    public async Task A_full_disk_is_an_outage_and_nothing_accepted_is_lost()
    {
        await using var server = await ServerAsync("outage-disk", diskMegabytes: 400);
        var database = await Schema.CreateDatabaseAsync(server);
        await using var world = await StartAsync(postgres, new DeskOptions { Database = database, Settings = OutageDesk.ManyCalls() });
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-7001;1.50"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");

        await server.FillDiskAsync();
        List<string> accepted = [];
        List<PageAnswer> refused = [];
        List<(int, bool)> events = [];
        // Room that pages still have is used up first.
        for (var number = 0; number < 600 && (refused.Count < 3 || events.Count(answer => answer.Item1 == 503) < 3); number++)
        {
            var write = await world.CreateCaseAsync($"full {number}");
            if (write.Status != 200) refused.Add(write);
            var (status, retry) = await world.ShipAsync($"SO-8{number:000}");
            events.Add((status, retry));
            if (status == 202) accepted.Add($"SO-8{number:000}");
        }

        Assert.NotEmpty(refused);
        Assert.All(refused, answer => Assert.Equal(("503 unavailable", true), (answer.Outcome, answer.RetryAfter is not null)));
        Assert.All(events, answer => Assert.True(answer is (202, false) or (503, true), $"{answer}"));
        Assert.Equal(200, (await world.ReadCaseAsync()).Status);

        await server.FreeDiskAsync();
        var watch = Stopwatch.StartNew();
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.CreateCaseAsync("room again")).Status), TimeSpan.FromMinutes(1));
        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        Assert.True(approved.Status < 300, approved.Text);
        await world.WaitForJobAsync(Ada, job, "succeeded");
        foreach (var number in accepted) await world.ShippedAsync(number, TimeSpan.FromMinutes(1));
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"{watch.Elapsed}");
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state NOT IN ('succeeded')"));
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0"));
    }

    /// <summary>
    /// Two instances, with a job inside a step, a job that waits, events just accepted, a webhook that the receiver has not taken yet and an open
    /// page. Then PostgreSQL goes away and comes back.
    /// </summary>
    [Theory]
    [InlineData("stopped")]
    [InlineData("without a free connection")]
    // These two take minutes: a killed server recovers, and a frozen one answers nobody, so calls wait for their time limits.
    [InlineData("killed", Explicit = true)]
    [InlineData("paused", Explicit = true)]
    public async Task PostgreSQL_away_and_back_loses_nothing_that_was_accepted(string how)
    {
        var isFull = how == "without a free connection";
        await using var server = await ServerAsync("outage-away", durable: how is "stopped" or "killed",
            settings: isFull ? ["max_connections=40", "superuser_reserved_connections=0"] : []);
        var database = await Schema.CreateDatabaseAsync(server);
        await using var world = await StartAsync(postgres, new DeskOptions { Database = database, Settings = OutageDesk.ManyCalls() });
        var second = await world.AddInstanceAsync();
        Product[] both = [world.First, second];
        var held = new TaskCompletionSource();
        world.Erp.Script.Next(Reply.Until(held.Task));
        world.Receiver.Script.Next(Reply.Busy(503, 5));
        await using var page = await world.OpenAsync(Ada, cases: [OfAda], on: second);

        var waiting = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-6001;1.50"u8.ToArray()));
        await world.WaitForJobAsync(Ada, waiting, "waiting");
        var running = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", Csv(6100, 25)));
        await world.WaitForJobAsync(Ada, running, "waiting");
        await ApproveAsync(world, running);
        await Eventually.TrueAsync(() => world.Erp.Requests.Count == 1, what: "the first step of the job");
        Assert.Equal(200, (await world.ChangeCaseAsync("Before")).Status);
        for (var number = 0; number < 3; number++) Assert.Equal((202, false), await world.ShipAsync($"SO-620{number}"));

        List<NpgsqlConnection> hogs = [];
        var outage = Stopwatch.StartNew();
        try
        {
            switch (how)
            {
                case "stopped": await server.StopAsync(); break;
                case "killed": await server.KillAsync(); break;
                case "paused": await server.PauseAsync(); break;
                default: await TakeAllConnectionsAsync(server, hogs); break;
            }

            foreach (var instance in both)
            {
                var watch = Stopwatch.StartNew();
                var write = await world.CreateCaseAsync("While away", instance);
                Assert.Equal(("503 unavailable", true), (write.Outcome, write.RetryAfter is not null));
                Assert.Equal((503, true), await world.ShipAsync("SO-6300", instance));
                Assert.Equal("503 unavailable", (await world.AskStatusAsync(instance)).Outcome);
                var (status, body) = await OutageDesk.HealthAsync(instance);
                Assert.Equal((503, """{"dataverse":"available","postgresql":"unavailable"}"""), (status, body));
                Assert.Equal(200, (await OutageDesk.HealthAsync(instance, "ready")).Status);
                Assert.Equal(200, (await world.ReadCaseAsync(instance)).Status);
                TestContext.Current.TestOutputHelper!.WriteLine($"{how}: five requests to one instance took {watch.Elapsed.TotalSeconds:0.0} s.");
                // Each of them answers long before a page or a proxy would give up.
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"{watch.Elapsed}");
            }

            Assert.DoesNotContain(world.Dataverse.Rows("smp_case"), row => (string?)row["smp_title"] == "While away");
            // The step of the job has done its work outside and cannot store that.
            held.SetResult();
        }
        finally
        {
            held.TrySetResult();
            foreach (var hog in hogs) await hog.DisposeAsync();
            if (how is "stopped" or "killed") await server.StartAgainAsync();
            if (how == "paused") await server.UnpauseAsync();
        }

        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: away for {outage.Elapsed.TotalSeconds:0.0} s.");
        var back = Stopwatch.StartNew();
        var limit = TimeSpan.FromMinutes(1);
        await Eventually.PassesAsync(async () => Assert.Equal((202, false), await world.ShipAsync("SO-6300")), limit);
        foreach (var instance in both) await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.CreateCaseAsync("Back", instance)).Status), limit);
        // The content of files is in tables without a log, so a crash of the server loses it (architecture.md, temporary files).
        var filesStay = how != "killed";
        await ApproveAsync(world, waiting);
        foreach (var number in (string[])["SO-6200", "SO-6201", "SO-6202", "SO-6300"]) await world.ShippedAsync(number, limit);
        await world.WaitForJobAsync(Ada, waiting, filesStay ? "succeeded" : "failed");
        if (!filesStay) Assert.Contains("upload the file again", (await world.JobAsync(Ada, waiting)).Text, StringComparison.Ordinal);

        // The job that ran has read its file already. When the server is back before its step gives up, it goes on, also after a crash.
        var goesOn = true;
        await Eventually.PassesAsync(async () =>
        {
            var job = (await world.JobAsync(Ada, running)).Json;
            var state = job.GetProperty("state").GetString();
            goesOn = state == "succeeded";
            Assert.True(goesOn || (!filesStay && state == "failed" && job.ToString().Contains("upload the file again", StringComparison.Ordinal)), job.ToString());
        }, limit);

        await Eventually.TrueAsync(() => world.Receiver.Requests.Any(request => request.Status < 300), limit, "the webhook of before the outage");
        var seen = page.Events.Count;
        Assert.Equal(200, (await world.ChangeCaseAsync("After")).Status);
        await page.UntilAsync(() => page.Events.Skip(seen).Any(received => received.Event == "changed"), "the change after the return", limit);
        Assert.False(page.HasEnded);
        foreach (var instance in both) await Eventually.PassesAsync(async () => Assert.Equal(200, (await OutageDesk.HealthAsync(instance)).Status), limit);
        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: everything went on {back.Elapsed.TotalSeconds:0.0} s after the return.");
        Assert.True(back.Elapsed < limit, $"{back.Elapsed}");

        // The ERP system did each batch once: three of the job that ran, or the one of before the crash, and one of the job that waited.
        Assert.Equal((goesOn ? 3 : 1) + (filesStay ? 1 : 0), world.Erp.Effects);
        // Orders of the job that ran (10 before the crash), of the job that waited, and of the four events. Each once.
        Assert.Equal((goesOn ? 25 : 10) + (filesStay ? 1 : 0) + 4, world.Dataverse.Rows("smp_order").Count(row => ((string?)row["smp_number"])!.StartsWith("SO-6", StringComparison.Ordinal)));
        // No job counts the outage as a failure of its own. The receiver of webhooks refused once on purpose.
        Assert.Equal((filesStay ? 0L : 1L) + (goesOn ? 0 : 1), await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type <> 'webhook:erp' AND (failures > 0 OR state IN ('failed', 'cancelled'))"));
        // The pools give their connections back by themselves, and none leaks.
        Assert.True(await world.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE application_name LIKE 'Portaqor%'") < 40);
    }

    /// <summary>Every packet to and from PostgreSQL is late, as with a server in another region or an overloaded network.</summary>
    [Fact]
    public async Task A_slow_database_slows_calls_down_and_breaks_nothing()
    {
        var direct = await Schema.CreateDatabaseAsync(postgres);
        var target = new NpgsqlConnectionStringBuilder(direct);
        await using var slow = new CutConnection(target.Port);
        target.Port = slow.Port;
        await using var world = await StartAsync(postgres, new DeskOptions
        {
            Database = target.ConnectionString, Settings = new(OutageDesk.ManyCalls()) { ["Test:Database"] = direct },
        });
        var second = await world.AddInstanceAsync();
        await using var page = await world.OpenAsync(Ada, cases: [OfAda], on: second);

        slow.Delay = TimeSpan.FromMilliseconds(150);
        var watch = Stopwatch.StartNew();
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", Csv(6400, 25)));
        await world.WaitForJobAsync(Ada, job, "waiting");
        await ApproveAsync(world, job);
        var seen = page.Events.Count;
        Assert.Equal(200, (await world.ChangeCaseAsync("Slowly")).Status);
        Assert.Equal((202, false), await world.ShipAsync("SO-6500", second));
        await world.WaitForJobAsync(Ada, job, "succeeded");
        await world.ShippedAsync("SO-6500", TimeSpan.FromMinutes(1));
        await page.UntilAsync(() => page.Events.Skip(seen).Any(received => received.Event == "changed"), "the change", TimeSpan.FromSeconds(30));
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count > 0, TimeSpan.FromSeconds(30), "the webhook");
        Assert.Equal(200, (await OutageDesk.HealthAsync(second)).Status);
        TestContext.Current.TestOutputHelper!.WriteLine($"With 150 ms each way the flows took {watch.Elapsed.TotalSeconds:0.0} s.");

        slow.Delay = TimeSpan.Zero;
        Assert.Equal(200, (await world.CreateCaseAsync("Fast again", second)).Status);
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0 OR state IN ('failed', 'cancelled')"));
    }

    private static async Task ApproveAsync(DeskWorld world, Guid job)
    {
        await Eventually.PassesAsync(async () =>
        {
            var answer = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
            Assert.True(answer.Status < 300, answer.Text);
        }, TimeSpan.FromMinutes(1));
    }

    private static byte[] Csv(int first, int count) => Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(first, count).Select(number => $"SO-{number};1.50")));

    /// <summary>Holds every connection that the server has, and ends those of the product.</summary>
    private static async Task TakeAllConnectionsAsync(PostgresServer server, List<NpgsqlConnection> hogs)
    {
        var text = server.ConnectionString() + ";Pooling=false;Application Name=hog";
        await Eventually.TrueAsync(async () =>
        {
            while (true)
            {
                var connection = new NpgsqlConnection(text);
                try
                {
                    await connection.OpenAsync(Token);
                    hogs.Add(connection);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.TooManyConnections)
                {
                    await connection.DisposeAsync();
                    break;
                }
            }

            await using var end = new NpgsqlCommand("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE application_name LIKE 'Portaqor%'", hogs[0]);
            return (long)(await end.ExecuteScalarAsync(Token))! == 0;
        }, what: "no connection left for the product");
    }

    private static async Task<PostgresServer> ServerAsync(string name, int? diskMegabytes = null, bool durable = false, string[]? settings = null)
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        name = $"{Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "tests"}-{name}";
        return diskMegabytes is { } size ? await PostgresServer.StartOnDiskAsync(size, name) : await PostgresServer.StartAsync(name, durable, settings ?? []);
    }

    private static async Task ReadOnlyAsync(PostgresServer server, bool isReadOnly)
    {
        await using var source = NpgsqlDataSource.Create(server.ConnectionString() + ";Pooling=false");
        foreach (var sql in (string[])[$"ALTER SYSTEM SET default_transaction_read_only = {(isReadOnly ? "on" : "off")}", "SELECT pg_reload_conf()"])
        {
            await using var command = source.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(Token);
        }
    }
}
