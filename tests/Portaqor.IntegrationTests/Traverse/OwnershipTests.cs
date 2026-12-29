using System.Collections.Concurrent;
using System.Diagnostics;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>
/// One owner at a time. Several engines work on one database, and connections break at the worst moments. Handlers write to a table of the consumer,
/// where a second owner would leave a second row.
/// </summary>
public sealed class OwnershipTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>Two attempts of one job whose times overlap, or one step that ran twice.</summary>
    private const string Overlaps = """
        SELECT a.job, a.step, a.attempt, a.worker, b.step, b.attempt, b.worker FROM work_done a JOIN work_done b ON a.job = b.job AND a.id < b.id
         WHERE a.ended IS NULL OR b.began < a.ended OR (a.step = b.step AND a.step <> '')
        """;

    private static Task<int> HurryAsync(JobLab lab) => lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");

    /// <summary>Uses a connection of its own, as the code of a consumer does.</summary>
    private static async Task WorkAsync(JobLab lab, Guid job, int attempt, string step, TimeSpan duration, CancellationToken cancellationToken)
    {
        var id = await lab.ScalarAsync<long>("INSERT INTO work_done (job, attempt, step) VALUES ($1, $2, $3) RETURNING id", job, attempt, step);
        try
        {
            await Task.Delay(duration, cancellationToken);
        }
        finally
        {
            await lab.ExecuteAsync("UPDATE work_done SET ended = nextval('work_order'), ended_at = clock_timestamp() WHERE id = $1", id);
        }
    }

    [Fact]
    public async Task A_slow_claim_is_renewed_before_the_handler_runs()
    {
        var attempts = new ConcurrentQueue<int>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, stop) =>
        {
            await context.StepAsync("write", (_, _) => Task.FromResult(true), stop);
            attempts.Enqueue(context.Attempt);
            return new Answer("");
        }));
        var instance = lab.Add();
        var job = await instance.StartJobAsync("work", new Note(""), Ada);
        await using var other = await lab.Source.OpenConnectionAsync(JobLab.Token);
        await using var claim = await other.BeginTransactionAsync(JobLab.Token);
        await using (var command = new NpgsqlCommand(EngineSql.Lock, other)) await command.ExecuteNonQueryAsync(JobLab.Token);
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())")));
        // The server has not claimed the job yet. Its lease will be fresh, though the request is older than StopAfter.
        await Task.Delay(JobLab.Short.StopAfter, JobLab.Token);
        await claim.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal([1], attempts);
        Assert.Equal(["started", "succeeded"], await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task Many_instances_claim_every_job_once_and_keep_the_limits()
    {
        var most = new ConcurrentQueue<(long Contact, long Site)>();
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).AtMost(9).Handle(async (c, _, cancellationToken) =>
        {
            // Each job counts who runs beside it, so a limit that is passed for a moment is seen too.
            var counts = (await lab.ListAsync(
                "SELECT count(*) FILTER (WHERE contact_id = $1), count(*) FROM portaqor.job WHERE state = 'running' AND site = $2", c.Originator.ContactId!.Value, c.Site.Name))[0].Split(' ');
            most.Enqueue((long.Parse(counts[0], null), long.Parse(counts[1], null)));
            await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromMilliseconds(5), cancellationToken);
            return new Answer("");
        }));
        var instances = Enumerable.Range(0, 6).Select(_ => lab.Add(new JobInstanceOptions { Workers = 8 })).ToList();
        var contacts = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        for (var number = 0; number < 600; number++) await instances[0].StartJobAsync("work", new Note(""), contacts[number % 6], number % 4 == 0 ? "partners" : "customers");
        await Task.WhenAll(instances.Select(instance => instance.StartAsync()));
        await Eventually.PassesAsync(async () => Assert.Equal(600L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")), TimeSpan.FromSeconds(40));

        Assert.Equal(600L, await lab.ScalarAsync<long>("SELECT count(DISTINCT job) FROM work_done"));
        Assert.Equal(600L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done"));
        Assert.Equal(1, await lab.ScalarAsync<int>("SELECT max(attempt) FROM portaqor.job"));
        // Two for each contact, nine for each site and type.
        Assert.Equal(2, most.Max(count => count.Contact));
        Assert.InRange(most.Max(count => count.Site), 5, 9);
    }

    [Fact]
    public async Task An_error_that_PostgreSQL_answers_does_not_keep_lost_jobs()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var lost = await instance.StartJobAsync("work", new Note(""), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 second'");
        await instance.StartJobAsync("work", new Note(""), Ada);
        // From now on each claim fails, and PostgreSQL says so. That is no outage.
        await lab.ExecuteAsync("""
            CREATE FUNCTION public.refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'no claims today'; END $$;
            CREATE TRIGGER refuse BEFORE UPDATE ON portaqor.job FOR EACH ROW WHEN (OLD.state = 'queued' AND NEW.state = 'running') EXECUTE FUNCTION public.refuse();
            """);
        await instance.StartAsync();
        await lab.WaitForAsync(lost, "queued");
        Assert.Equal(["worker_lost"], await lab.TimelineAsync(lost));
        Assert.Contains(lab.Logs, line => line.Contains("could not claim jobs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_claim_waits_for_the_claim_of_another_instance()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            return new Answer("");
        }));
        var instance = lab.Add();
        for (var number = 0; number < 4; number++) await instance.StartJobAsync("long", new Note(""), Ada);
        // It takes the two newest. The older ones were given back in the meantime, for example, so this instance would choose them.
        await using var other = await lab.Source.OpenConnectionAsync(JobLab.Token);
        await using var claim = await other.BeginTransactionAsync(JobLab.Token);
        await using (var command = new NpgsqlCommand($"{EngineSql.Lock}; UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() + interval '1 minute' WHERE id IN (SELECT id FROM portaqor.job ORDER BY id DESC LIMIT 2)", other))
            await command.ExecuteNonQueryAsync(JobLab.Token);
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())")));
        await claim.CommitAsync(JobLab.Token);
        await Task.Delay(500, JobLab.Token);
        // The contact has its two running jobs already. A count that did not see the other claim would allow two more.
        Assert.Equal(["queued 2", "running 2"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1 ORDER BY 1"));
    }

    [Fact]
    public async Task A_job_that_loses_its_worker_again_continues_at_once_too()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
        {
            if (c.Attempt < 3)
            {
                // As if the process were gone: its lease has ended.
                await lab.ExecuteAsync("UPDATE portaqor.job SET worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1", c.JobId);
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }

            return new Answer($"attempt {c.Attempt}");
        }));
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("long", new Note(""), Ada);
        // The pause before the next attempt after an error grows to 30 seconds and more. After a lost worker the lease was the pause.
        await lab.WaitForAsync(job, "succeeded", TimeSpan.FromSeconds(20));
        Assert.Equal("2 3", (await lab.ListAsync("SELECT failures, attempt FROM portaqor.job"))[0]);
        Assert.Equal(["started", "worker_lost", "started", "worker_lost", "started", "succeeded"], await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task Broken_connections_neither_lose_nor_repeat_a_step()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("steps").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle(async (c, _, cancellationToken) =>
        {
            var sum = 0;
            for (var number = 0; number < 3; number++)
            {
                var name = $"step {number}";
                sum += await c.StepAsync(name, async (_, token) =>
                {
                    await WorkAsync(lab, c.JobId, c.Attempt, name, TimeSpan.FromMilliseconds(10), token);
                    return 1;
                }, cancellationToken);
            }

            await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
            return new Answer("", sum);
        }));
        await using var cut = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        await using var other = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        // Stores the jobs and inputs over a good connection.
        var page = lab.Add();
        // A long lease, because here only the connections are in question.
        var times = JobLab.Short with { Lease = TimeSpan.FromSeconds(20), StopAfter = TimeSpan.FromSeconds(15) };
        var jobs = new List<Guid>();
        for (var number = 0; number < 40; number++)
        {
            var contact = Guid.NewGuid();
            var job = await page.StartJobAsync("steps", new Note(""), contact);
            jobs.Add(job);
            await page.Call(contact).Jobs.SendInputAsync(job, "go", new Note(""), JobLab.Token);
        }

        await lab.StartAsync(new JobInstanceOptions { Port = cut.Port, Times = times });
        await lab.StartAsync(new JobInstanceOptions { Port = other.Port, Times = times });
        using var end = new CancellationTokenSource();
        var cutting = Task.Run(async () =>
        {
            for (var round = 0; !end.IsCancellationRequested; round++)
            {
                var connection = round % 2 == 0 ? cut : other;
                if (round % 3 == 0) connection.CutRequests(1);
                else connection.CutAnswers(1);
                await Task.Delay(40, JobLab.Token);
            }
        }, JobLab.Token);
        try
        {
            await Eventually.PassesAsync(async () =>
            {
                await HurryAsync(lab);
                Assert.Equal(40L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'"));
            }, TimeSpan.FromSeconds(60));
        }
        finally
        {
            await end.CancelAsync();
            await cutting;
        }

        Assert.Empty(await lab.ListAsync(Overlaps));
        Assert.Equal(120L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done"));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0 OR result->>'number' <> '3'"));
    }

    /// <param name="isSilent">The network swallows everything and closes nothing, so no request ends by itself.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_instance_without_a_database_stops_its_handler_before_another_one_takes_the_job(bool isSilent)
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
        {
            await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromSeconds(c.Attempt == 1 ? 60 : 0.1), cancellationToken);
            return new Answer($"attempt {c.Attempt}");
        }));
        await using var cut = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        var alone = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        var job = await alone.StartJobAsync("long", new Note(""), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done")));
        Cut(true);
        await lab.StartAsync();
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal(1, await lab.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", job));
        // The lease was still valid when the first handler had stopped.
        Assert.True(await lab.ScalarAsync<bool>("SELECT w.ended_at < t.at FROM work_done w, portaqor.job_timeline t WHERE t.job_id = w.job AND w.attempt = 1 AND t.kind = 'worker_lost'"));
        Cut(false);
        // The first instance learns that the job is not its own any more, and changes nothing.
        await Task.Delay(1500, JobLab.Token);
        Assert.Equal("attempt 2", await lab.ScalarAsync<string>("SELECT result->>'text' FROM portaqor.job WHERE id = $1", job));
        Assert.Equal(["started", "worker_lost", "started", "succeeded"], await lab.TimelineAsync(job));
        Assert.Empty(await lab.ListAsync(Overlaps));

        void Cut(bool isCut)
        {
            if (isSilent) cut.Delay = isCut ? TimeSpan.FromHours(1) : TimeSpan.Zero;
            else cut.IsDown = isCut;
        }
    }

    [Fact]
    public async Task An_outage_of_the_database_is_no_failure_of_the_jobs()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1).Handle(async (c, _, cancellationToken) =>
        {
            await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromSeconds(c.Attempt == 1 ? 60 : 0.1), cancellationToken);
            return new Answer("");
        }));
        await using var cut = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        var first = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        var jobs = new List<Guid>();
        for (var number = 0; number < 4; number++) jobs.Add(await first.StartJobAsync("long", new Note(""), Guid.NewGuid()));
        await Eventually.PassesAsync(async () => Assert.Equal(4L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done")));
        cut.IsDown = true;
        // Longer than the lease: all of them have ended when the server is back.
        await Task.Delay(TimeSpan.FromSeconds(4), JobLab.Token);
        cut.IsDown = false;
        foreach (var job in jobs) await lab.WaitForAsync(job, "succeeded");
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT sum(failures)::bigint FROM portaqor.job"));
        Assert.Equal(["started", "given_back", "started", "succeeded"], await lab.TimelineAsync(jobs[0]));
        Assert.Equal("database", await lab.ScalarAsync<string>("SELECT DISTINCT detail->>'reason' FROM portaqor.job_timeline WHERE kind = 'given_back'"));
        Assert.Empty(await lab.ListAsync(Overlaps));
    }

    /// <summary>The job is stored as ended, so the line that tells of another worker would send the reader after one that there never was.</summary>
    [Fact]
    public async Task A_stored_end_whose_answer_was_lost_is_not_reported_as_the_work_of_another_worker()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (_, _, cancellationToken) =>
        {
            await finish.Task.WaitAsync(cancellationToken);
            return new Answer("");
        }));
        await using var cut = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        var times = JobLab.Short with { Lease = TimeSpan.FromSeconds(60), StopAfter = TimeSpan.FromSeconds(50) };
        var instance = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port, Times = times });
        var job = await instance.StartJobAsync("work", new Note(""), Ada);
        await lab.WaitForAsync(job, "running");
        cut.CutAnswerTo(request => request.Contains("SET state = $2, result = $3", StringComparison.Ordinal));
        finish.SetResult();
        await Eventually.TrueAsync(() => cut.HasCutAnswer);
        // Away for longer than the commit tries, so it cannot be found out whether the end is stored.
        cut.IsDown = true;
        await Eventually.TrueAsync(() => lab.Logs.Any(line => line.Contains("could not be stored yet", StringComparison.Ordinal)), TimeSpan.FromSeconds(30));
        cut.IsDown = false;
        await lab.WaitForAsync(job, "succeeded");
        await Eventually.TrueAsync(() => lab.Logs.Any(line => line.Contains("was stored by an earlier try", StringComparison.Ordinal)), TimeSpan.FromSeconds(20));

        Assert.DoesNotContain(lab.Logs, line => line.Contains("belongs to another worker", StringComparison.Ordinal));
        Assert.Equal(["started", "succeeded"], await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task After_an_outage_an_instance_waits_before_it_calls_a_worker_lost()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        await using var cut = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);
        var pause = TimeSpan.FromSeconds(3);
        // Stores the jobs over a good connection.
        var page = lab.Add();
        await lab.StartAsync(new JobInstanceOptions { Port = cut.Port, Times = JobLab.Short with { SweepAfterConnected = pause } });
        await LostAsync(await AddLostAsync());
        cut.IsDown = true;
        await Eventually.TrueAsync(() => lab.Logs.Any(line => line.Contains("The engine could not", StringComparison.Ordinal)));
        // The worker of this one had no chance to renew its lease either.
        var job = await AddLostAsync();
        var watch = Stopwatch.StartNew();
        cut.IsDown = false;
        await LostAsync(job);
        Assert.True(watch.Elapsed >= pause, $"Swept {watch.Elapsed} after the outage.");

        async Task<Guid> AddLostAsync()
        {
            // Not due, so that nobody claims it before it looks lost.
            var id = await page.StartJobAsync("work", new Note(""), page.Call(Guid.NewGuid()), start => start with { Delay = TimeSpan.FromHours(1) });
            await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1", id);
            return id;
        }

        Task LostAsync(Guid id) => Eventually.PassesAsync(async () => Assert.Contains("worker_lost", await lab.TimelineAsync(id)));
    }

    [Fact]
    public async Task A_database_that_cannot_store_is_an_outage_too()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("work").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var pause = TimeSpan.FromSeconds(3);
        var page = lab.Add();
        await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { SweepAfterConnected = pause } });
        // Not due, so that nobody claims it. Its worker renews no more, and the lease ends during the outage.
        var job = await page.StartJobAsync("work", new Note(""), page.Call(Guid.NewGuid()), start => start with { Delay = TimeSpan.FromHours(1) });
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() + interval '2 seconds' WHERE id = $1", job);
        // Reading works, and every change of a job fails as on a full disk.
        await lab.ExecuteAsync("""
            CREATE FUNCTION public.full_disk() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'could not extend file' USING ERRCODE = '53100'; END $$;
            CREATE TRIGGER full_disk BEFORE UPDATE ON portaqor.job FOR EACH STATEMENT EXECUTE FUNCTION public.full_disk()
            """);
        // Longer than the pause, so that an instance that took these errors for answers would sweep as soon as it can.
        await Task.Delay(pause + TimeSpan.FromSeconds(2), JobLab.Token);
        Assert.DoesNotContain("worker_lost", await lab.TimelineAsync(job));

        var watch = Stopwatch.StartNew();
        await lab.ExecuteAsync("DROP TRIGGER full_disk ON portaqor.job");
        await Eventually.PassesAsync(async () => Assert.Contains("worker_lost", await lab.TimelineAsync(job)));
        // The workers of an instance that could not store had no chance to renew their leases either.
        Assert.True(watch.Elapsed >= pause - TimeSpan.FromSeconds(0.5), $"Swept {watch.Elapsed} after the outage.");
    }

    [Fact]
    public async Task Every_write_of_a_worker_that_lost_its_job_is_refused()
    {
        var refused = new ConcurrentQueue<string>();
        var allowed = new ConcurrentQueue<string>();
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("child").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer("")));
            p.Scope("board").WithoutRecord("test").Allow(Rule.SignedIn());
            p.Message<Note>("hint", "board");
            p.State<Note>("typing", "board", expiresAfter: TimeSpan.FromMinutes(5));
            p.Webhook<Note>("note.changed");
            p.Job<Note, Answer>("old").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("go").Handle(async (c, input, cancellationToken) =>
            {
                // Another worker has the job now. Nobody has told this one.
                await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = attempt + 1, worker_id = gen_random_uuid(), lease_until = now() + interval '1 hour' WHERE id = $1", c.JobId);
                try
                {
                    switch (input.Text)
                    {
                        case "progress":
                            await c.ReportAsync(new JobProgress(50, "late"), cancellationToken);
                            await Task.Delay(300, CancellationToken.None);
                            _ = c.Originator;
                            break;
                        case "step":
                            await c.StepAsync("late", (_, _) => Task.FromResult(1), cancellationToken);
                            break;
                        case "wait":
                            await c.WaitForAsync<Note>("go", TimeSpan.FromMinutes(1), cancellationToken);
                            break;
                        case "message":
                            await c.Live.SendAsync("board", "x", new Note("late"), cancellationToken);
                            break;
                        case "job":
                            await c.Jobs.StartAsync("child", new Note("late"), cancellationToken);
                            break;
                        case "state":
                            await c.State.SetAsync("typing", "x", "entry", new Note("late"), cancellationToken);
                            break;
                        case "webhook":
                            await c.Webhooks.SendAsync(new Note("late"), cancellationToken);
                            break;
                        case "end":
                            refused.Enqueue("end");
                            return new Answer("late");
                    }

                    allowed.Enqueue(input.Text);
                }
                catch (JobLostException)
                {
                    refused.Enqueue(input.Text);
                }

                return new Answer("late");
            });
        });
        // Nothing but the fence tells it: the renewal comes too late for this test. The lost jobs stay running for the database, and one site gets three
        // quarters of the slots, so there are more slots than jobs.
        var receiver = new Dictionary<string, string?>
        {
            ["Portaqor:WebhookEndpoints:erp:Url"] = "https://erp.example.test/hooks",
            ["Portaqor:WebhookEndpoints:erp:Types:0"] = "note.changed",
            ["Portaqor:WebhookEndpoints:erp:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
        };
        var instance = await lab.StartAsync(new JobInstanceOptions { Workers = 12, Settings = receiver, Times = new EngineTimes { SweepAfterConnected = TimeSpan.FromHours(1) } });
        string[] writes = ["progress", "step", "wait", "message", "job", "state", "webhook", "end"];
        foreach (var write in writes) await instance.StartJobAsync("old", new Note(write), Guid.NewGuid());
        await Eventually.TrueAsync(() => refused.Count + allowed.Count == writes.Length, what: "all writes");
        await Task.Delay(500, JobLab.Token);

        Assert.Empty(allowed);
        Assert.Equal(["2 running - - -"], await lab.ListAsync("SELECT DISTINCT attempt, state, percent, result::text, wait_name FROM portaqor.job"));
        Assert.Equal((long)writes.Length, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(["started"], await lab.ListAsync("SELECT DISTINCT kind FROM portaqor.job_timeline"));
        Assert.Equal(0L, await lab.ScalarAsync<long>("""
            SELECT (SELECT count(*) FROM portaqor.job_step) + (SELECT count(*) FROM portaqor.event WHERE kind <> 'job') + (SELECT count(*) FROM portaqor.audit_entry)
                 + (SELECT count(*) FROM portaqor.shared_state) + (SELECT count(*) FROM portaqor.webhook_delivery)
            """));
    }

    [Fact]
    public async Task The_same_job_given_twice_to_one_instance_never_runs_twice_at_once()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
        {
            if (await lab.ScalarAsync<long>("SELECT count(*) FROM work_done") > 0)
            {
                await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromSeconds(0.2), cancellationToken);
                return new Answer("second");
            }

            // It is told to stop at once, but what it has begun takes a little longer.
            await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromSeconds(1.5), CancellationToken.None);
            return new Answer("first");
        }));
        var instance = await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { RenewEvery = TimeSpan.FromSeconds(30), StopAfter = TimeSpan.FromSeconds(40), Lease = TimeSpan.FromSeconds(60) } });
        var job = await instance.StartJobAsync("long", new Note(""), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done")));
        // A failover has lost the claim, so the server gives out the same attempt again.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'queued', attempt = 0, worker_id = NULL, lease_until = NULL WHERE id = $1", job);
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("second 1", (await lab.ListAsync("SELECT result->>'text', attempt FROM portaqor.job"))[0]);
        Assert.Empty(await lab.ListAsync(Overlaps));
    }

    [Fact]
    public async Task A_stopping_instance_gives_its_jobs_back_at_once()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, input, cancellationToken) =>
        {
            await c.StepAsync("saved", async (_, token) =>
            {
                await WorkAsync(lab, c.JobId, c.Attempt, "saved", TimeSpan.Zero, token);
                return 1;
            }, cancellationToken);
            // The deaf one ignores the signal.
            if (c.Attempt == 1 && input.Text != "quick") await Task.Delay(TimeSpan.FromSeconds(8), input.Text == "deaf" ? CancellationToken.None : cancellationToken);
            return new Answer("");
        }));
        // One site gets a part of the slots only, so eight jobs need more than eight.
        var stopping = await lab.StartAsync(new JobInstanceOptions { Workers = 12 });
        var jobs = new List<Guid>();
        for (var number = 0; number < 8; number++) jobs.Add(await stopping.StartJobAsync("long", new Note(number == 0 ? "deaf" : ""), Guid.NewGuid()));
        await Eventually.PassesAsync(async () => Assert.Equal(8L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_step")));
        await lab.StartAsync(new JobInstanceOptions { Workers = 12 });
        var stop = stopping.StopAsync();
        // Long before the lease ends: seven at once, and the deaf one at the end of the time for a shutdown.
        await Eventually.PassesAsync(async () => Assert.Equal(7L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")), TimeSpan.FromSeconds(1.5));
        await stop.WaitAsync(TimeSpan.FromSeconds(4), JobLab.Token);
        await lab.WaitForAsync(jobs[0], "succeeded", TimeSpan.FromSeconds(2));
        Assert.Equal("0 0", (await lab.ListAsync("SELECT max(failures), max(deferrals) FROM portaqor.job"))[0]);
        // A claim that was on its way at the stop can take a job that was just given back. It gives it back again without running it.
        var timeline = string.Join(' ', await lab.TimelineAsync(jobs[0]));
        Assert.True(timeline is "started given_back started succeeded" or "started given_back started given_back started succeeded", timeline);
        Assert.Equal(8L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done"));
        // An instance that stops takes nothing new.
        var late = await stopping.StartJobAsync("long", new Note("quick"), Ada);
        await lab.WaitForAsync(late, "succeeded");
    }

    [Fact]
    public async Task A_claim_that_is_on_its_way_at_a_stop_gives_its_job_back_without_running_it()
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
        {
            await WorkAsync(lab, c.JobId, c.Attempt, "", c.Attempt == 1 ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, cancellationToken);
            return new Answer("");
        }));
        var stopping = await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { QueryLimit = TimeSpan.FromSeconds(30) } });
        var job = await stopping.StartJobAsync("long", new Note(""), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM work_done")));

        // The next claim of the instance is sent and waits, as on a server or a machine that is busy. Then the instance stops.
        await using var other = await lab.Source.OpenConnectionAsync(JobLab.Token);
        await using var turn = await other.BeginTransactionAsync(JobLab.Token);
        await using (var command = new NpgsqlCommand(EngineSql.Lock, other)) await command.ExecuteNonQueryAsync(JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())")));
        var stop = stopping.StopAsync();
        await lab.WaitForAsync(job, "queued");
        await turn.CommitAsync(JobLab.Token);
        await stop;
        Assert.Equal(["started", "given_back", "started", "given_back"], await lab.TimelineAsync(job));

        await lab.StartAsync();
        await lab.WaitForAsync(job, "succeeded");
        Assert.Equal("0 3 0", (await lab.ListAsync("SELECT failures, attempt, deferrals FROM portaqor.job"))[0]);
        // The handler never ran for the second claim.
        Assert.Equal(["1", "3"], await lab.ListAsync("SELECT attempt FROM work_done ORDER BY attempt"));
    }

    [Fact]
    public async Task Without_notifications_new_jobs_and_cancellations_still_arrive()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
            return new Answer("");
        }));
        lab.Signals.IsBroken = true;
        var instance = await lab.StartAsync();
        var job = await instance.StartJobAsync("long", new Note(""), Ada);
        await lab.WaitForAsync(job, "running", TimeSpan.FromSeconds(1.5));
        await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        await lab.WaitForAsync(job, "cancelled", TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public async Task A_wrong_clock_of_an_instance_changes_nothing(int minutes)
    {
        JobLab lab = null!;
        await using var made = lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("long").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (c, _, cancellationToken) =>
        {
            await WorkAsync(lab, c.JobId, c.Attempt, "", TimeSpan.FromSeconds(5), cancellationToken);
            return new Answer("");
        }));
        // The right one sweeps, and the lease ends after three seconds without a renewal.
        var wrong = await lab.StartAsync(new JobInstanceOptions { Time = new ShiftedTime(TimeSpan.FromMinutes(minutes)) });
        var job = await wrong.StartJobAsync("long", new Note(""), Ada);
        await lab.WaitForAsync(job, "running");
        await lab.StartAsync();
        // A busy machine makes it a little later. The wrong clock would make it ten minutes, or lose the job.
        await lab.WaitForAsync(job, "succeeded", TimeSpan.FromSeconds(30));
        Assert.Equal(["started", "succeeded"], await lab.TimelineAsync(job));
        Assert.InRange(await lab.ScalarAsync<double>("SELECT extract(epoch FROM finished_at - started_at)::float8 FROM portaqor.job"), 4.5, 30);
    }

    private sealed class ShiftedTime(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + shift;
    }
}
