using System.Globalization;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>
/// Two processes on one PostgreSQL, and something happens to one of them at each step of a job. The outside service keeps the ledger: what was accepted,
/// what was asked of it and what it did.
/// </summary>
public sealed class CampaignTests(PostgresFixture postgres)
{
    private const string Killed = "killed";
    private const string Frozen = "frozen";
    private const string CutOff = "cut off";

    private const string Stored = """
        SELECT concat_ws(' | ', j::text,
            (SELECT string_agg(s.name || ' ' || s.attempt, ', ' ORDER BY s.name) FROM portaqor.job_step s WHERE s.job_id = j.id),
            (SELECT string_agg(t.kind || ' ' || t.attempt, ', ' ORDER BY t.seq) FROM portaqor.job_timeline t WHERE t.job_id = j.id))
          FROM portaqor.job j WHERE j.id = $1
        """;

    /// <summary>The settings of a process that reaches PostgreSQL through a connection that the test can cut.</summary>
    private static Action<Dictionary<string, string?>, NpgsqlConnectionStringBuilder> Through(CutConnection? cut) => (_, connection) =>
    {
        if (cut is not null) (connection.Port, connection.Timeout) = (cut.Port, 2);
    };

    public static TheoryData<string, string> Troubles()
    {
        var data = new TheoryData<string, string>();
        foreach (var point in new[] { "accepted", "begin", "effect", "saved", "end", "waiting" })
        {
            foreach (var trouble in new[] { Killed, Frozen, CutOff }) data.Add(point, trouble);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Troubles))]
    public async Task A_job_is_done_once_whatever_happens_to_its_process(string point, string trouble)
    {
        await using var world = await HostWorld.StartAsync(postgres);
        await using var cut = new CutConnection(world.DatabasePort);
        await using var first = await world.StartHostAsync(Through(trouble == CutOff ? cut : null), roles: point == "accepted" ? "Api" : null);
        // The answer to this point comes only when the trouble is over.
        var release = point is "accepted" or "waiting" ? null : world.Hold(point, attempt: 1);
        var contact = Guid.NewGuid();
        var job = await world.StartJobAsync(first, contact, point == "waiting" ? "wait" : "x");
        if (point == "waiting") await world.WaitForAsync(job, "waiting");
        else if (release is not null) await world.ReachedAsync(point, attempt: 1);
        await using var second = await world.StartHostAsync();

        switch (trouble)
        {
            case Killed:
                await first.KillAsync();
                break;
            case Frozen:
                first.Freeze();
                break;
            default:
                cut.IsDown = true;
                break;
        }

        // A job that runs or waits only continues here. One that nobody has claimed, or whose worker is gone, is taken over.
        if (point == "waiting") await world.SendAnswerAsync(second, job, contact);
        else if (release is not null) await world.LostAsync(job);
        await world.WaitForAsync(job, "succeeded", TimeSpan.FromSeconds(30));
        var finished = await world.ScalarAsync(Stored, job);

        // The first one comes back with whatever it still wanted to do.
        release?.TrySetResult();
        first.Resume();
        cut.IsDown = false;
        if (trouble != Killed)
        {
            // It is alive and works again, so it had its chance. A stop then waits for everything that it still does.
            await second.StopAsync();
            if (point != "accepted") await world.WaitForAsync(await world.StartJobAsync(first), "succeeded", TimeSpan.FromSeconds(30));
            Assert.Equal(0, await first.StopAsync());
        }

        Assert.Equal(finished, await world.ScalarAsync(Stored, job));
        // One effect. The service is asked twice only when it had answered and the step was not stored yet, and then with the same key.
        var asked = world.Service.Requests.Where(request => request.Address == "/effect" && request.Headers["Idempotency-Key"] == $"{job:D}/effect").Count();
        Assert.Equal(point == "effect" ? 2 : 1, asked);
        Assert.Equal(await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job"), world.Service.Effects.ToString(CultureInfo.InvariantCulture));
        // A job that was taken from its worker has one failure. One that waited or was never claimed has none.
        Assert.Equal(release is null ? "0" : "1", await world.ScalarAsync("SELECT failures::text FROM portaqor.job WHERE id = $1", job));
        Assert.Equal("effect last", await world.ScalarAsync("SELECT string_agg(name, ' ' ORDER BY name) FROM portaqor.job_step WHERE job_id = $1", job));
        Assert.Equal("1", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'succeeded'", job));
    }

    [Fact]
    public async Task No_accepted_job_is_lost_or_done_twice_while_processes_are_killed_frozen_and_cut_off()
    {
        const int Rounds = 9;
        const int PerRound = 12;
        await using var world = await HostWorld.StartAsync(postgres);
        // Each point takes a while, so that a trouble finds jobs at all of them.
        world.Service.Script.Always(Reply.After(TimeSpan.FromMilliseconds(250)));
        var cuts = new[] { new CutConnection(world.DatabasePort), new CutConnection(world.DatabasePort) };
        var hosts = new ProductProcess[2];
        var accepted = new List<(Guid Job, Guid Contact, bool Waits)>();
        var sent = new HashSet<Guid>();
        try
        {
            for (var slot = 0; slot < 2; slot++) hosts[slot] = await world.StartHostAsync(Through(cuts[slot]));
            // Fixed, so that a failed run can be repeated. Every kind of trouble comes three times.
            var random = new Random(20260925);
            var troubles = Enumerable.Range(0, Rounds).Select(round => new[] { Killed, Frozen, CutOff }[round % 3]).OrderBy(_ => random.Next()).ToList();
            foreach (var trouble in troubles)
            {
                var victim = random.Next(2);
                var other = 1 - victim;
                for (var number = 0; number < PerRound; number++)
                {
                    var contact = Guid.NewGuid();
                    var waits = number % 4 == 0;
                    accepted.Add((await world.StartJobAsync(hosts[number % 2], contact, waits ? "wait" : "x"), contact, waits));
                }

                await Task.Delay(random.Next(100, 900), JobLab.Token);
                switch (trouble)
                {
                    case Killed:
                        await hosts[victim].KillAsync();
                        break;
                    case Frozen:
                        hosts[victim].Freeze();
                        break;
                    default:
                        cuts[victim].IsDown = true;
                        break;
                }

                // Longer than the lease of three seconds, so that the other one takes over.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(5))
                {
                    await SendInputsAsync(hosts[other]);
                    await Task.Delay(200, JobLab.Token);
                }

                if (trouble == Killed)
                {
                    await hosts[victim].DisposeAsync();
                    hosts[victim] = await world.StartHostAsync(Through(cuts[victim]));
                }
                else
                {
                    hosts[victim].Resume();
                    cuts[victim].IsDown = false;
                }
            }

            await Eventually.PassesAsync(async () =>
            {
                await SendInputsAsync(hosts[0]);
                Assert.Equal("0", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job WHERE finished_at IS NULL"));
            }, TimeSpan.FromSeconds(90));
            foreach (var host in hosts) Assert.Equal(0, await host.StopAsync());
        }
        finally
        {
            foreach (var host in hosts) await (host?.DisposeAsync() ?? ValueTask.CompletedTask);
            foreach (var cut in cuts) await cut.DisposeAsync();
        }

        // The two ledgers agree: every accepted job succeeded, and no other job exists.
        var ids = accepted.Select(entry => entry.Job).Order().Select(id => id.ToString("D")).ToList();
        Assert.Equal(string.Join(' ', ids), await world.ScalarAsync("SELECT string_agg(id::text, ' ' ORDER BY id::text) FROM portaqor.job WHERE state = 'succeeded'"));
        Assert.Equal($"{ids.Count}", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job"));
        // Each had its one effect outside, however often it was asked for, and every finished step is stored once.
        var keys = world.Service.Requests.Where(request => request.Address == "/effect").Select(request => request.Headers["Idempotency-Key"]).ToList();
        Assert.Equal(ids.Select(id => $"{id}/effect").Order(StringComparer.Ordinal), keys.Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(ids.Count, world.Service.Effects);
        Assert.Equal($"{2 * ids.Count}", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job_step"));
        Assert.Equal($"{ids.Count}", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job_timeline WHERE kind = 'succeeded'"));
        // The troubles hit jobs on their way, or this test would prove little.
        var lost = await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job_timeline WHERE kind = 'worker_lost'");
        TestContext.Current.TestOutputHelper?.WriteLine($"{ids.Count} jobs, {lost} lost workers, {keys.Count} effect requests.");
        Assert.NotEqual("0", lost);

        async Task SendInputsAsync(ProductProcess host)
        {
            var waiting = await world.ScalarAsync("SELECT string_agg(id::text, ' ') FROM portaqor.job WHERE state = 'waiting'");
            foreach (var id in (waiting ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).Where(id => !sent.Contains(id)).ToList())
            {
                await world.SendAnswerAsync(host, id, accepted.Single(entry => entry.Job == id).Contact);
                sent.Add(id);
            }
        }
    }

    [Fact]
    public async Task Two_processes_run_each_due_time_once_while_one_is_frozen_cut_off_or_killed()
    {
        await using var world = await HostWorld.StartAsync(postgres);
        // A clock of the database that the test sets. PostgreSQL finds these functions first because of the search path.
        await world.ScalarAsync("""
            CREATE SCHEMA fake;
            CREATE TABLE fake.clock (value timestamptz NOT NULL);
            INSERT INTO fake.clock VALUES ('2027-05-05T10:00:30Z');
            CREATE FUNCTION fake.clock_timestamp() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
            CREATE FUNCTION fake.statement_timestamp() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
            CREATE FUNCTION fake.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
            """);
        await using var cut = new CutConnection(world.DatabasePort);
        Task<ProductProcess> StartAsync(string name, CutConnection? through = null) => world.StartHostAsync((settings, connection) =>
        {
            Through(through)(settings, connection);
            settings["JobHost:Schedule"] = "* * * * *";
            (connection.SearchPath, connection.ApplicationName) = ("fake,pg_catalog", name);
        });
        Task ClockAsync(string time) => world.ScalarAsync($"UPDATE fake.clock SET value = '2027-05-05T{time}Z'");
        Task RanAsync(int jobs) => Eventually.PassesAsync(async () => Assert.Equal($"{jobs}", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.job WHERE state = 'succeeded'")),
            TimeSpan.FromSeconds(30));

        await using var first = await StartAsync("first");
        await using var second = await StartAsync("second", cut);
        await Eventually.PassesAsync(async () => Assert.Equal("1", await world.ScalarAsync("SELECT count(*)::text FROM portaqor.schedule")));

        // Frozen over a due time, and awake when it is over.
        first.Freeze();
        await ClockAsync("10:01:01");
        await RanAsync(1);
        first.Resume();

        // Cut off over a due time, and back when it is over.
        cut.IsDown = true;
        await ClockAsync("10:02:01");
        await RanAsync(2);
        cut.IsDown = false;

        // Killed in the middle of starting the job: its transaction has moved the schedule and waits to write the run.
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(JobLab.Token);
        await using var held = await blocker.BeginTransactionAsync(JobLab.Token);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE portaqor.schedule_run IN EXCLUSIVE MODE", blocker))
            await lockTable.ExecuteNonQueryAsync(JobLab.Token);
        await ClockAsync("10:03:01");
        string? stuck = null;
        await Eventually.PassesAsync(async () =>
        {
            stuck = await world.ScalarAsync(
                """
                SELECT max(a.application_name)
                  FROM pg_stat_activity a JOIN pg_locks l ON a.pid = l.pid
                 WHERE a.datname = current_database() AND a.application_name IN ('first', 'second')
                   AND l.relation = 'portaqor.schedule_run'::regclass AND NOT l.granted
                """);
            Assert.NotNull(stuck);
        });
        var (victim, survivor, name) = stuck == "first" ? (first, second, "first") : (second, first, "second");
        await victim.KillAsync();
        await held.RollbackAsync(JobLab.Token);
        await RanAsync(3);

        // Killed while the job of a due time runs. Both are there again.
        await using var third = await StartAsync(name);
        var begin = new TaskCompletionSource();
        world.Service.Script.Always(Reply.Until(begin.Task), request => request.Address == "/at/begin?attempt=1");
        var before = world.Service.Requests.Count;
        await ClockAsync("10:04:01");
        string? runner = null;
        await Eventually.TrueAsync(() => (runner = world.Service.Requests.Skip(before).FirstOrDefault(request => request.Address == "/at/begin?attempt=1")?.Headers["Process"]) is not null);
        var running = runner == third.Id.ToString(CultureInfo.InvariantCulture) ? third : survivor;
        await running.KillAsync();
        // The lease of three seconds is over, by the clock of the database.
        await ClockAsync("10:04:20");
        await RanAsync(4);
        begin.SetResult();
        await ClockAsync("10:05:01");
        await RanAsync(5);

        Assert.Equal("10:01 started, 10:02 started, 10:03 started, 10:04 started, 10:05 started", await world.ScalarAsync(
            "SELECT string_agg(to_char(due_at AT TIME ZONE 'UTC', 'HH24:MI') || ' ' || outcome, ', ' ORDER BY due_at) FROM portaqor.schedule_run"));
        Assert.Equal("5 5", await world.ScalarAsync("SELECT concat_ws(' ', count(*), count(DISTINCT job_id)) FROM portaqor.schedule_run"));
        Assert.Equal(5, world.Service.Effects);
        Assert.Equal("5 1", await world.ScalarAsync("SELECT concat_ws(' ', count(*), sum(failures)) FROM portaqor.job"));
    }
}
