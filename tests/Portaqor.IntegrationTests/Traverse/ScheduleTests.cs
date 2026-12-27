using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Portaqor.Calls;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

public sealed class ScheduleTests(PostgresFixture postgres)
{
    private static readonly EngineTimes Fast = JobLab.Short with { RegisterSchedulesEvery = TimeSpan.FromSeconds(0.1), PollEvery = TimeSpan.FromSeconds(0.05) };

    private static void Report(PortaqorBuilder p, Func<Note, Task>? run = null) => p.Job<Note, Answer>("report").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Handle(async (_, input, _) =>
    {
        await (run?.Invoke(input) ?? Task.CompletedTask);
        return new Answer("");
    });

    /// <summary>
    /// A clock of the database that a test sets. PostgreSQL finds these functions first because of the search path, and the product names no schema for them.
    /// </summary>
    private static Task<int> AddClockAsync(JobLab lab, string start) => lab.ExecuteAsync($"""
        CREATE SCHEMA fake;
        CREATE TABLE fake.clock (value timestamptz NOT NULL);
        INSERT INTO fake.clock VALUES ('{start}');
        CREATE FUNCTION fake.clock_timestamp() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
        CREATE FUNCTION fake.statement_timestamp() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
        CREATE FUNCTION fake.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT value FROM fake.clock';
        """);

    [Theory]
    // Both changes of the clock in Kyiv, and one of the half hours of Lord Howe Island. Times in UTC.
    [InlineData("Europe/Kyiv", "30 3 * * *", "2027-03-27T23:45", 12, "03-28T01:00", "00:00 00:30 01:00 01:30 02:00 02:30")]
    [InlineData("Europe/Kyiv", "30 3 * * *", "2027-10-30T23:45", 12, "10-31T00:30", "00:00 00:30 01:00 01:30 02:00 02:30")]
    [InlineData("Australia/Lord_Howe", "45 1 * * *", "2027-04-03T14:15", 9, "04-03T14:45", "14:30 15:00 15:30 16:00 16:30")]
    public async Task Two_instances_run_each_due_time_once_through_clock_changes(string zone, string daily, string start, int steps, string expectedDaily, string expectedHalf)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p);
            p.Schedule("daily", daily, zone).Starts("report", new Note("daily")).OnSites("customers", "partners");
            p.Schedule("half", "*/30 * * * *", zone).Starts("report", new Note("half")).OnSites("customers");
        });
        await AddClockAsync(lab, start + "Z");
        for (var number = 0; number < 2; number++) await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" });
        for (var step = 0; step <= steps; step++)
        {
            var clock = DateTimeOffset.Parse(start + "Z", CultureInfo.InvariantCulture).AddMinutes(15 * step);
            await lab.ExecuteAsync("UPDATE fake.clock SET value = $1", clock);
            await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at > $1 AND definition_seen_at >= $1", clock)));
            await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        }

        const string Runs = "SELECT to_char(r.due_at AT TIME ZONE 'UTC', '{0}'), r.outcome, r.skipped, j.input->>'text' FROM portaqor.schedule_run r JOIN portaqor.job j ON j.id = r.job_id WHERE r.name = '{1}' ORDER BY r.due_at";
        Assert.Equal([$"{expectedDaily} started 0 daily"], await lab.ListAsync(string.Format(CultureInfo.InvariantCulture, Runs, "MM-DD\"T\"HH24:MI", "daily")));
        Assert.Equal(expectedHalf.Split(' ').Select(time => $"{time} started 0 half"), await lab.ListAsync(string.Format(CultureInfo.InvariantCulture, Runs, "HH24:MI", "half")));
        Assert.Equal(expectedHalf.Split(' ').Length + 1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task An_instance_that_comes_too_late_changes_nothing()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p);
            p.Schedule("often", "* * * * *", "Etc/UTC").Starts("report", new Note("")).OnSites("customers");
        });
        await AddClockAsync(lab, "2027-05-05T10:00:58Z");
        // Asks for the due time once and then follows its own clock, so it still wants to run what the other one has long finished.
        await lab.StartAsync(new JobInstanceOptions { Times = Fast with { RegisterSchedulesEvery = TimeSpan.FromMinutes(1) }, SearchPath = "fake,pg_catalog" });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T10:01:00Z'");
        await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")), TimeSpan.FromSeconds(1.5));
        await Eventually.TrueAsync(() => lab.Logs.Any(line => line.Contains("starts nothing here", StringComparison.Ordinal)));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule s JOIN portaqor.job j ON j.id = s.last_job_id"));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run"));
    }

    [Fact]
    public async Task A_run_is_left_out_while_the_previous_one_is_active()
    {
        var release = new TaskCompletionSource();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p, _ => release.Task);
            p.Schedule("often", "* * * * *", "Etc/UTC").Starts("report", new Note("")).OnSites("customers");
        });
        await AddClockAsync(lab, "2027-05-05T10:00:30Z");
        var instance = await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await RunMinuteAsync(1);
        var control = (IJobControl)instance.Services.GetService(typeof(IJobControl))!;
        await RunMinuteAsync(2);
        // By hand neither.
        var work = instance.Units.Begin();
        control.RunSchedule(work, "often");
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(JobLab.Token))).Code);
        release.SetResult();
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        await RunMinuteAsync(3);
        Assert.Equal(["started", "overlap", "started"], await lab.ListAsync("SELECT outcome FROM portaqor.schedule_run ORDER BY due_at"));
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        work = instance.Units.Begin();
        var manual = control.RunSchedule(work, "often");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(manual, "succeeded");
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run WHERE outcome = 'manual' AND job_id = $1", manual));
        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(() => control.RunSchedule(instance.Units.Begin(), "unknown")).Code);

        async Task RunMinuteAsync(int minute)
        {
            var clock = DateTimeOffset.Parse($"2027-05-05T10:0{minute}:01Z", CultureInfo.InvariantCulture);
            await lab.ExecuteAsync("UPDATE fake.clock SET value = $1", clock);
            await Eventually.PassesAsync(async () => Assert.Equal((long)minute, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run")));
        }
    }

    [Theory]
    [InlineData(Missed.RunOnce, "11:59:59", "started 1", 1, 12, 1)]
    [InlineData(Missed.RunOnce, "13:00:01", "started 3", 1, 14, 3)]
    [InlineData(Missed.Skip, "12:20:00", "started 2", 1, 13, 2)]
    [InlineData(Missed.Skip, "12:20:01", "missed 3", 0, 13, 2)]
    [InlineData(Missed.RunOnce, "12:20:01", "started 2", 1, 13, 2)]
    public async Task The_grace_period_is_checked_after_waiting_for_the_schedule_lock(Missed missed, string released, string expected, int jobs, int next, int earlier)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p);
            var schedule = p.Schedule("hourly", "0 * * * *", "UTC").Starts("report", new Note("")).OnSites("customers").MissedRuns(missed);
            if (missed == Missed.Skip) schedule.StartWithin(TimeSpan.FromMinutes(20));
        });
        await AddClockAsync(lab, "2027-05-05T09:30Z");
        var clock = new FakeTimeProvider();
        // The runner knows the 10:00 occurrence and can reach 12:00 without registering again.
        await lab.StartAsync(new JobInstanceOptions
        {
            Times = Fast with { RegisterSchedulesEvery = TimeSpan.FromHours(4) },
            SearchPath = "fake,pg_catalog",
            Time = clock,
            // Inspect the queue before a worker can claim the job.
            Services = services => services.Remove(services.Single(service => service.ImplementationType == typeof(JobEngine))),
        });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = '2027-05-05T10:00Z'")));
        await using var connection = await lab.Source.OpenConnectionAsync(JobLab.Token);
        await using var transaction = await connection.BeginTransactionAsync(JobLab.Token);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM portaqor.schedule FOR NO KEY UPDATE", connection, transaction))
            await hold.ExecuteScalarAsync(JobLab.Token);
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T12:00Z'");
        clock.Advance(TimeSpan.FromMinutes(150));
        await Eventually.TrueAsync(async () =>
        {
            // The first poll timer may have been created just after the clock advanced.
            clock.Advance(Fast.PollEvery);
            return await lab.ScalarAsync<bool>("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid)))
                """, connection.ProcessID);
        });
        // The database clock can be on either side of the estimated occurrence when the lock is released.
        await lab.ExecuteAsync("UPDATE fake.clock SET value = $1::text::timestamptz", $"2027-05-05T{released}Z");
        await transaction.CommitAsync(JobLab.Token);

        await Eventually.PassesAsync(async () =>
        {
            clock.Advance(Fast.PollEvery);
            Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run"));
        });
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = $1", new DateTimeOffset(2027, 5, 5, next, 0, 0, TimeSpan.Zero)));
        Assert.Equal([expected], await lab.ListAsync("SELECT outcome, skipped FROM portaqor.schedule_run"));
        Assert.Equal(jobs, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(jobs, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued' AND (context->'schedule'->>'skipped')::int = $1", earlier));
        Assert.Equal(jobs, await lab.ScalarAsync<long>("SELECT count(last_job_id) FROM portaqor.schedule"));
    }

    [Fact]
    public async Task Missed_runs_are_made_up_once_and_only_when_asked()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p);
            p.Schedule("skips", "0 * * * *", "Etc/UTC").Starts("report", new Note("skips")).OnSites("customers");
            p.Schedule("makes-up", "0 * * * *", "Etc/UTC").Starts("report", new Note("makes-up")).MissedRuns(Missed.RunOnce).OnSites("customers");
        });
        await AddClockAsync(lab, "2027-05-05T09:30Z");
        var options = new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" };
        var first = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = '2027-05-05T10:00Z'")));
        await first.StopAsync();
        // Off at 10, 11 and 12.
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T12:30Z'");
        await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = '2027-05-05T13:00Z'")));
        Assert.Equal(["makes-up started 2", "skips missed 3"], await lab.ListAsync("SELECT name, outcome, skipped FROM portaqor.schedule_run ORDER BY name"));
        Assert.Equal(["makes-up"], await lab.ListAsync("SELECT input->>'text' FROM portaqor.job"));
    }

    [Fact]
    public async Task A_scheduled_deadline_notice_and_its_follow_up_commit_once_across_retries()
    {
        var assignee = Guid.NewGuid();
        Action<PortaqorBuilder> Register(params string[] sites) => p =>
        {
            p.Message<Note>("case.deadline");
            p.Job<Note, None>("follow-up").WithoutRecord("Track delivery of the reminder.").Allow(Rule.Systems())
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<Note, None>("remind").WithoutRecord("Daily case deadline reminder.").Allow(Rule.Systems()).Handle(async (context, notice, stop) =>
            {
                await context.StepAsync("notify", async (_, token) =>
                {
                    var recipients = new LiveAudience(roles: ["Case Manager", "Supervisor"], contacts: [assignee]);
                    await context.Live.SendAsync(recipients, notice, token);
                    await context.Jobs.StartAsync("follow-up", notice, token);
                    if (context.Attempt == 1) throw new PermanentJobException("Stopped before saving.");
                }, stop);
                if (context.Attempt == 2) throw new PermanentJobException("Stopped after saving.");
                return None.Value;
            });
            p.Schedule("deadlines", "0 9 * * *", "UTC").OnSites(sites).Starts("remind", new Note("Cases are due today."));
        };

        await using var lab = await JobLab.CreateAsync(postgres, Register("customers"));
        await AddClockAsync(lab, "2027-05-05T08:59Z");
        var options = new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" };
        var first = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T09:00:01Z'");
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'failed'")));
        var job = await lab.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule");
        await first.StopAsync();
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.event WHERE subject = 'case.deadline'"));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type = 'follow-up'"));

        // A newly added portal must not see a reminder queued for customers.
        var second = await lab.StartAsync(options with { Register = Register("customers", "partners") });
        foreach (var state in new[] { "failed", "succeeded" })
        {
            var work = second.Units.Begin();
            second.Services.GetRequiredService<IJobControl>().Retry(work, job, "staff:1");
            await work.CommitAsync(JobLab.Token);
            await lab.WaitForAsync(job, state);
        }

        await Eventually.PassesAsync(async () => Assert.Equal(["customers succeeded"], await lab.ListAsync("SELECT site, state FROM portaqor.job WHERE job_type = 'follow-up'")));
        Assert.Equal(["main customers audience Cases are due today."], await lab.ListAsync(
            "SELECT environment, site, kind, payload->'data'->>'text' FROM portaqor.event WHERE subject = 'case.deadline'"));
    }

    [Fact]
    public async Task A_scheduled_job_keeps_its_original_due_time_on_retry_and_distinguishes_manual_runs()
    {
        var runs = new System.Collections.Concurrent.ConcurrentQueue<ScheduleRun?>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("report").WithoutRecord("test").Allow(Rule.Systems()).Handle((context, _, _) =>
            {
                runs.Enqueue(context.Schedule);
                if (runs.Count == 1) throw new PermanentJobException("Retry this report.");
                return Task.FromResult(new Answer(""));
            });
            p.Schedule("hourly", "0 * * * *", "UTC").Starts("report", new Note("")).StartWithin(TimeSpan.FromMinutes(20)).OnSites("customers");
        });
        await AddClockAsync(lab, "2027-05-05T09:30Z");
        var options = new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" };
        var first = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await first.StopAsync();
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T12:10Z'");
        var second = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'failed'")));
        var failed = await lab.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule");
        var control = second.Services.GetRequiredService<IJobControl>();
        var work = second.Units.Begin();
        control.Retry(work, failed, "staff:1");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(failed, "succeeded");
        work = second.Units.Begin();
        var id = control.RunSchedule(work, "hourly");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(id, "succeeded");
        var expected = new ScheduleRun(new DateTimeOffset(2027, 5, 5, 12, 0, 0, TimeSpan.Zero), 2);
        Assert.Equal([expected, expected, new ScheduleRun(null, 0)], runs);
        Assert.True(runs.Last()!.IsManual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_of_an_earlier_run_cannot_overlap_another_run(bool legacy)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p, _ => Interlocked.Increment(ref calls) == 1 ? throw new PermanentJobException("Try again later.") : release.Task);
            p.Schedule("daily", "0 3 * * *", "Etc/UTC").Starts("report", new Note("")).OnSites("customers");
        });
        var instance = await lab.StartAsync(new JobInstanceOptions { Times = Fast });
        var control = instance.Services.GetRequiredService<IJobControl>();
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        var failed = await ManualAsync();
        await lab.WaitForAsync(failed, "failed");
        if (legacy)
        {
            // Its history can expire before the job if it ran for long enough.
            await lab.ExecuteAsync("UPDATE portaqor.job SET context = '{}' WHERE id = $1", failed);
            await lab.ExecuteAsync("DELETE FROM portaqor.schedule_run WHERE job_id = $1", failed);
        }

        var active = await ManualAsync();
        try
        {
            Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(RetryAsync)).Code);
            Assert.Equal("failed", await lab.StateAsync(failed));
            Assert.Equal(active, await lab.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule"));
        }
        finally
        {
            release.SetResult();
        }

        await lab.WaitForAsync(active, "succeeded");
        await RetryAsync();
        await lab.WaitForAsync(failed, "succeeded");
        Assert.Equal(failed, await lab.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule"));
        Assert.Equal(legacy ? 1L : 2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run"));

        async Task<Guid> ManualAsync()
        {
            var work = instance.Units.Begin();
            var id = control.RunSchedule(work, "daily");
            await work.CommitAsync(JobLab.Token);
            return id;
        }

        async Task RetryAsync()
        {
            var work = instance.Units.Begin();
            control.Retry(work, failed, "staff:1");
            await work.CommitAsync(JobLab.Token);
        }
    }

    [Fact]
    public async Task A_child_job_of_a_schedule_does_not_take_its_parents_place_on_retry()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Report(p);
            p.Schedule("daily", "0 3 * * *", "Etc/UTC").Starts("report", new Note("")).OnSites("customers");
        });
        var instance = lab.Add();
        var parent = Guid.NewGuid();
        var call = instance.Call(originator: new Originator(OriginatorKind.Schedule, Name: "daily"));
        var child = await instance.StartJobAsync("report", new Note("child"), call);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.schedule (environment, site, name, definition_hash, cron, time_zone, last_job_id)
            VALUES ('main', 'customers', 'daily', 'x', '0 3 * * *', 'Etc/UTC', $1)
            """, parent);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'failed', finished_at = now() WHERE id = $1", child);
        var work = instance.Units.Begin();
        instance.Services.GetRequiredService<IJobControl>().Retry(work, child, "staff:1");
        await work.CommitAsync(JobLab.Token);
        Assert.Equal(parent, await lab.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule"));
        Assert.Equal("queued", await lab.StateAsync(child));
    }

    [Theory]
    [InlineData("partners")]
    [InlineData(null)]
    public async Task A_schedule_cannot_run_queued_work_on_a_site_it_no_longer_covers(string? newSite)
    {
        var handled = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Action<PortaqorBuilder> Register(string? site) => p =>
        {
            Report(p, input =>
            {
                handled.Enqueue(input.Text);
                return Task.CompletedTask;
            });
            if (site is not null) p.Schedule("daily", "0 3 * * *", "Etc/UTC").Starts("report", new Note("direct")).OnSites(site);
        };

        await using var lab = await JobLab.CreateAsync(postgres, Register("customers"));
        await AddClockAsync(lab, "2027-05-05T12:00Z");
        var options = new JobInstanceOptions { SearchPath = "fake,pg_catalog" };
        var old = lab.Add(options);
        var schedule = old.Registrations.Schedules["daily"];
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.schedule (environment, site, name, definition_hash, cron, time_zone)
            VALUES ('main', 'customers', 'daily', $1, '0 3 * * *', 'Etc/UTC')
            """, ScheduleRunner.Hash(schedule));
        var work = old.Units.Begin();
        var direct = old.Services.GetRequiredService<IJobControl>().RunSchedule(work, "daily");
        await work.CommitAsync(JobLab.Token);
        var originator = new Originator(OriginatorKind.Schedule, Name: "daily");
        var child = await old.StartJobAsync("report", new Note("child"), old.Call(originator: originator));

        var current = await lab.StartAsync(options with { Register = Register(newSite) });
        var caller = newSite is null ? current.Call(Guid.NewGuid()) : current.Call(site: newSite, originator: originator);
        var allowed = await current.StartJobAsync("report", new Note("allowed"), caller);
        await lab.WaitForAsync(allowed, "succeeded");
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        Assert.Equal(["allowed"], handled);
        Assert.Equal("denied", await lab.StateAsync(direct));
        Assert.Equal("denied", await lab.StateAsync(child));
    }

    [Fact]
    public async Task During_an_upgrade_one_definition_counts()
    {
        static Action<PortaqorBuilder> Build(string cron, string text) => p =>
        {
            Report(p);
            p.Schedule("often", cron, "Etc/UTC").Starts("report", new Note(text)).OnSites("customers");
        };
        await using var lab = await JobLab.CreateAsync(postgres, Build("0 * * * *", "old"));
        // Less than two minutes before the first due time, or the jump of the clock would make the old one look gone.
        await AddClockAsync(lab, "2027-05-05T09:58:30Z");
        var old = await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" });
        // Its first sign has the real clock, from the default of the column. Beside the one of this test it would look long gone.
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE definition_seen_at = '2027-05-05T09:58:30Z'")));
        var newer = await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog", Register = Build("30 * * * *", "new") });
        var manual = newer.Units.Begin();
        newer.Services.GetRequiredService<IJobControl>().RunSchedule(manual, "often");
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => manual.CommitAsync(JobLab.Token))).Code);
        await SetAsync("2027-05-05T10:00:01Z", "2027-05-05T11:00Z");
        Assert.Equal(["old"], await lab.ListAsync("SELECT input->>'text' FROM portaqor.job"));
        // While it is active, the next run is left out.
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        await old.StopAsync();
        // Two minutes after the last sign of the old one the new definition takes over.
        await SetAsync("2027-05-05T10:29Z", "2027-05-05T10:30Z");
        await SetAsync("2027-05-05T10:30:01Z", "2027-05-05T11:30Z");
        Assert.Equal(["old", "new"], await lab.ListAsync("SELECT input->>'text' FROM portaqor.job ORDER BY id"));

        async Task SetAsync(string clock, string next)
        {
            await lab.ExecuteAsync("UPDATE fake.clock SET value = $1::text::timestamptz", clock);
            await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = $1::text::timestamptz", next)));
        }
    }

    [Fact]
    public async Task A_longer_grace_period_keeps_pending_occurrences_when_the_clock_rule_has_not_changed()
    {
        static Action<PortaqorBuilder> Build(int minutes) => p =>
        {
            Report(p);
            p.Schedule("daily", "0 3 * * *", "Etc/UTC").Starts("report", new Note("")).OnSites("customers").StartWithin(TimeSpan.FromMinutes(minutes));
        };

        await using var lab = await JobLab.CreateAsync(postgres, Build(5));
        await AddClockAsync(lab, "2027-05-05T02:59:30Z");
        var options = new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" };
        var old = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE definition_seen_at = '2027-05-05T02:59:30Z'")));
        await old.StopAsync();
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T03:10Z'");
        await lab.StartAsync(options with { Register = Build(20) });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at = '2027-05-06T03:00Z'")));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run WHERE outcome = 'started' AND due_at = '2027-05-05T03:00Z'"));
    }

    [Fact]
    public async Task A_changed_definition_cannot_replace_the_last_job_with_a_duplicate_due_time()
    {
        static Action<PortaqorBuilder> Build(string message) => p =>
        {
            Report(p);
            p.Schedule("daily", message == "new" ? "0 3 * * 1-5" : "0 3 * * *", "Etc/UTC").Starts("report", new Note(message)).OnSites("customers");
        };

        await using var lab = await JobLab.CreateAsync(postgres, Build("old"));
        await AddClockAsync(lab, "2027-05-05T02:59:30Z");
        var options = new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog" };
        var first = await lab.StartAsync(options);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T03:00:01Z'");
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")));
        await first.StopAsync();
        // During the five-minute takeover window the new definition sees the same 03:00 as due.
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T03:03:01Z'");
        await lab.StartAsync(options with { Register = Build("new") });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM portaqor.schedule WHERE definition_seen_at = '2027-05-05T03:03:01Z' AND next_due_at = '2027-05-06T03:00Z'")));
        Assert.Equal(["old"], await lab.ListAsync("SELECT input->>'text' FROM portaqor.job"));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule s JOIN portaqor.job j ON j.id = s.last_job_id"));
    }

    [Fact]
    public async Task Every_kind_of_originator_appears_in_job_log_and_audit()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            JobCaller.Register(p, "billing", "customers");
            p.Job<Note, Answer>("any").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Handle(Show);
            p.Job<Note, Answer>("form").WithoutRecord("test").Allow(Rule.Custom<QueueTests.Evaluator>()).StartableByPages().Public(new PublicLimits(64, 30, 10, 10), input => input.Text).Handle(Show);
            p.Schedule("often", "* * * * *", "Etc/UTC").Starts("any", new Note("schedule")).OnSites("customers", "partners");

            Task<Answer> Show(JobContext c, Note input, CancellationToken cancellationToken)
            {
                seen.Enqueue($"{input.Text}: {c.Originator.Kind} {c.Originator.Name} {string.Join(',', c.Sites.Select(site => site.Name))}");
                return Task.FromResult(new Answer(""));
            }
        });
        await AddClockAsync(lab, "2027-05-05T10:00:30Z");
        var instance = await lab.StartAsync(new JobInstanceOptions { Times = Fast, SearchPath = "fake,pg_catalog", Settings = JobCaller.Settings("billing") });
        var contact = Guid.NewGuid();
        await instance.StartJobAsync("any", new Note("contact"), contact);
        await instance.StartJobAsync("any", new Note("system"), instance.Call(originator: new Originator(OriginatorKind.System, Name: "billing")));
        await instance.StartJobAsync("form", new Note("visitor"), instance.Call(key: new byte[32]));
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        await lab.ExecuteAsync("UPDATE fake.clock SET value = '2027-05-05T10:01:01Z'");
        await Eventually.PassesAsync(async () => Assert.Equal(4L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")));

        Assert.Equal(["contact: Contact  customers", "schedule: Schedule often customers,partners", "system: System billing customers", "visitor: Visitor  customers"], seen.Order());
        string[] expected = [$"contact {contact} -", "schedule - often", "system - billing", "visitor - -"];
        Assert.Equal(expected, await lab.ListAsync("SELECT originator_kind, contact_id, originator_name FROM portaqor.job ORDER BY 1"));
        Assert.Equal(expected, await lab.ListAsync("SELECT originator_kind, contact_id, originator_name FROM portaqor.audit_entry ORDER BY 1"));
        Assert.Equal(["any", "any", "any", "form"], lab.Journal.Select(entry => entry.Work["job ".Length..]).Order());
    }
}
