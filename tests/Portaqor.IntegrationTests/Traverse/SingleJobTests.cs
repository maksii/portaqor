using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Jobs with <c>OneAtATime</c>, in every way in which a job begins. The starts of pages are in <c>JobStartTests</c>.</summary>
public sealed class SingleJobTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();
    private static readonly Guid Ben = Guid.NewGuid();

    private static readonly EngineTimes Fast = JobLab.Short with { RegisterSchedulesEvery = TimeSpan.FromSeconds(0.1), PollEvery = TimeSpan.FromSeconds(0.05) };

    /// <summary>One for each text. <c>fail</c> fails at once, everything else runs until <paramref name="release"/> ends.</summary>
    private static void Export(PortaqorBuilder p, Task release) => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems()))
        .Watch(Rule.Any(Rule.Owner(), Rule.Roles("Seller"))).Resubmittable().OneAtATime(input => input.Text.Split(' ')[0]).Handle(async (_, input, cancellationToken) =>
        {
            if (input.Text.EndsWith("fail", StringComparison.Ordinal)) throw new PermanentJobException("As asked.");
            await release.WaitAsync(cancellationToken);
            return new Answer(input.Text);
        });

    private static async Task<ErrorCode?> CodeAsync(Func<Task> run)
    {
        try
        {
            await run();
            return null;
        }
        catch (PortaqorException exception)
        {
            return exception.Code;
        }
    }

    [Fact]
    public async Task A_sweep_checks_all_types_together_and_adopts_only_those_with_older_jobs()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            for (var i = 0; i < 64; i++)
            {
                p.Job<Note, Answer>(i == 0 ? "export" : $"export{i}").WithoutRecord("test").Allow(Rule.SignedIn())
                    .OneAtATime(input => input.Text).Exclusive("order", input => input.Text)
                    .Handle((_, _, _) => Task.FromResult(new Answer("")));
            }
        });
        var bytes = 0;
        var replies = 0;
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer =>
            {
                Interlocked.Add(ref bytes, answer.Length);
                Interlocked.Increment(ref replies);
            },
        };
        var worker = lab.Add(new JobInstanceOptions { Port = counter.Port }).Services.GetRequiredService<SingleJobs>();
        // Warm the connection. Each sequential query needs at least one reply, sometimes split into several pieces.
        Assert.Equal(0, await worker.AdoptAllAsync(JobLab.Token));
        Interlocked.Exchange(ref bytes, 0);
        Interlocked.Exchange(ref replies, 0);
        Assert.Equal(0, await worker.AdoptAllAsync(JobLab.Token));
        var idle = Interlocked.Exchange(ref bytes, 0);
        var idleReplies = Interlocked.Exchange(ref replies, 0);

        var id = await StoreAsOlderAsync(lab, "A100");
        Assert.Equal(2, await worker.AdoptAllAsync(JobLab.Token));
        Assert.True(await lab.ScalarAsync<bool>("SELECT single_key IS NOT NULL AND lock_hash IS NOT NULL FROM portaqor.job WHERE id = $1", id));
        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {idle} bytes in {idleReplies} replies for an idle sweep of 64 types, {bytes} in {replies} for one older job.");
        Assert.InRange(idleReplies, 1, 16);
        Assert.InRange(replies, 1, 32);
    }

    [Fact]
    public async Task Repeated_starts_need_only_the_watch_rule_and_access_columns()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .Watch(Rule.Roles("Seller")).Cancel(Rule.Roles("Supervisor")).OneAtATime(input => input.Text)
            .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var input = new Note("A100");
        var id = await lab.Add().Call(Ada).Jobs.StartAsync("export", input, JobLab.Token);
        await lab.ExecuteAsync("UPDATE portaqor.job SET progress = jsonb_build_object('text', repeat('x', 60000)) WHERE id = $1", id);
        var bytes = 0;
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer => Interlocked.Add(ref bytes, answer.Length),
        };
        var api = lab.Add(new JobInstanceOptions { Port = counter.Port });
        lab.Access.Roles(Ben, "customers", "Seller");
        lab.Access.Asked.Clear();
        for (var i = 0; i < 10; i++) Assert.Equal(id, await api.Call(Ben).Jobs.StartAsync("export", input, JobLab.Token));
        lab.Access.Roles(Ben, "customers");
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => api.Call(Ben).Jobs.StartAsync("export", input, JobLab.Token)));
        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {bytes} bytes and the worker asked {lab.Access.Asked.Count} access questions.");
        Assert.InRange(bytes, 1, 32 * 1024);
        Assert.Equal(22, lab.Access.Asked.Count);
        Assert.DoesNotContain(lab.Access.Asked, question => question.Rule.Contains("Supervisor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_job_whose_worker_is_lost_stays_the_only_one_until_it_has_ended()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(2).OneAtATime(input => input.Text)
            .Handle(async (_, _, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
                return new Answer("");
            }));
        var api = lab.Add();
        var id = await api.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token);
        Assert.Equal(id, await api.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
        // Nobody hears of its worker again, and it was the last attempt. Until a sweep says so the job exists.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 2, failures = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 second'");
        Assert.Equal(id, await api.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token));

        var worker = await lab.StartAsync();
        await lab.WaitForAsync(id, "failed");
        Assert.Equal("worker_lost", await lab.ScalarAsync<string>("SELECT error_code FROM portaqor.job WHERE id = $1", id));
        var next = await worker.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token);
        Assert.NotEqual(id, next);
        await lab.WaitForAsync(next, "running");
    }

    [Fact]
    public async Task A_handler_gets_the_job_that_its_originator_may_watch_and_else_a_conflict()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Export(p, release.Task);
            p.Job<Note, Answer>("other").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(input => input.Text).Handle((_, _, _) => release.Task.ContinueWith(_ => new Answer(""), TaskScheduler.Default));
        });
        foreach (var seller in new[] { Ada, Ben }) lab.Access.Roles(seller, "customers", "Seller");
        var (first, second) = (await lab.StartAsync(), await lab.StartAsync());

        // At the same moment on two instances, each stored at once.
        var ids = await Task.WhenAll(Enumerable.Range(0, 12).Select(number => (number % 2 == 0 ? first : second).Call(number % 4 < 2 ? Ada : Ben).Jobs.StartAsync("export", new Note("A100"), JobLab.Token)));
        var id = Assert.Single(ids.Distinct());
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        var exception = await Assert.ThrowsAsync<PortaqorException>(() => first.Call(Guid.NewGuid()).Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
        Assert.Equal(ErrorCode.Conflict, exception.Code);
        Assert.DoesNotContain($"{id}", exception.ToString(), StringComparison.OrdinalIgnoreCase);
        var visitor = first.Call(key: [1, 2, 3]);
        Assert.Equal(ErrorCode.Denied, await CodeAsync(() => visitor.Jobs.StartAsync("export", new Note("A100"), JobLab.Token)));

        // Another key, type or site has nothing to do with it.
        await first.Call(Ada).Jobs.StartAsync("export", new Note("B200"), JobLab.Token);
        await first.Call(Ada).Jobs.StartAsync("other", new Note("A100"), JobLab.Token);
        await first.Call(Ada, "partners").Jobs.StartAsync("export", new Note("A100"), JobLab.Token);
        Assert.Equal(4L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        release.SetResult();
        await lab.WaitForAsync(id, "succeeded");
        Assert.NotEqual(id, await first.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
    }

    [Fact]
    public async Task Duplicate_start_after_a_refused_lock_never_returns_the_id_of_an_unstored_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .OneAtATime(input => input.Text, WhenRunning.RefuseDifferentInput).Exclusive("order", _ => "all")
            .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var call = instance.Call(Ada);
        var work = instance.Units.Begin();
        var id = await call.InUnitOfWorkAsync(work, async () =>
        {
            var started = await call.Jobs.StartAsync("export", new Note("first"), JobLab.Token);
            for (var attempt = 0; attempt < 2; attempt++)
                Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => call.Jobs.StartAsync("export", new Note("other"), JobLab.Token)));
            return started;
        });
        await work.CommitAsync(JobLab.Token);
        Assert.Equal([$"{id}"], await lab.ListAsync("SELECT id FROM portaqor.job"));
    }

    [Theory]
    [InlineData(WhenRunning.Refuse)]
    [InlineData(WhenRunning.RefuseDifferentInput)]
    public async Task Duplicate_handler_starts_check_pending_and_committed_input(WhenRunning policy)
    {
        var order = Guid.NewGuid();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .Watch(Rule.SignedIn()).OneAtATime(_ => order, policy).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        var instance = lab.Add();
        var call = instance.Call(Ada);
        var work = instance.Units.Begin();
        var first = new Note("first");
        var id = await call.InUnitOfWorkAsync(work, async () =>
        {
            var started = await call.Jobs.StartAsync("export", first, JobLab.Token);
            await CheckAsync(call.Jobs, started);
            return started;
        });
        await work.CommitAsync(JobLab.Token);
        await CheckAsync(instance.Call(Ben).Jobs, id);
        await lab.ExecuteAsync("UPDATE portaqor.job SET job_version = 2 WHERE id = $1", id);
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => instance.Call(Ada).Jobs.StartAsync("export", first, JobLab.Token)));

        async Task CheckAsync(IJobs jobs, Guid expected)
        {
            Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => jobs.StartAsync("export", new Note("other"), JobLab.Token)));
            if (policy == WhenRunning.Refuse) Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => jobs.StartAsync("export", first, JobLab.Token)));
            else Assert.Equal(expected, await jobs.StartAsync("export", first, JobLab.Token));
        }
    }

    [Fact]
    public async Task Two_starts_in_one_unit_of_work_are_one_job_and_a_race_of_two_units_ends_with_a_conflict()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, Task.CompletedTask));
        var instance = lab.Add();
        var call = instance.Call(Ada);
        var work = instance.Units.Begin();
        var ids = await call.InUnitOfWorkAsync(work, async () => new[]
        {
            await call.Jobs.StartAsync("export", new Note("A100"), JobLab.Token), await call.Jobs.StartAsync("export", new Note("A100 again"), JobLab.Token),
        });
        Assert.Equal(ids[0], ids[1]);
        var ben = instance.Call(Ben);
        var other = instance.Units.Begin();
        await ben.InUnitOfWorkAsync(other, () => ben.Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
        await work.CommitAsync(JobLab.Token);
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => other.CommitAsync(JobLab.Token)));
        Assert.Equal([$"{ids[0]}"], await lab.ListAsync("SELECT id FROM portaqor.job"));

        // A unit of work that was given up does not count.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now()");
        await call.InUnitOfWorkAsync(instance.Units.Begin(), () => call.Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
        var last = await call.Jobs.StartAsync("export", new Note("A100"), JobLab.Token);
        Assert.Equal("queued", await lab.StateAsync(last));
    }

    [Fact]
    public async Task The_job_that_takes_the_last_place_of_a_contact_is_found_before_its_limit_counts()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, Task.CompletedTask));
        var instance = lab.Add();
        for (var number = 0; number < 19; number++) await instance.Call(Ada).Jobs.StartAsync("export", new Note($"job{number}"), JobLab.Token);

        var call = instance.Call(Ada);
        await call.InUnitOfWorkAsync(instance.Units.Begin(), async () =>
        {
            var id = await call.Jobs.StartAsync("export", new Note("last"), JobLab.Token);
            Assert.Equal(id, await call.Jobs.StartAsync("export", new Note("last again"), JobLab.Token));
            Assert.Equal(ErrorCode.Limited, await CodeAsync(() => call.Jobs.StartAsync("export", new Note("other"), JobLab.Token)));
            return 0;
        });

        // At the same moment, each stored at once.
        var ids = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => instance.Call(Ada).Jobs.StartAsync("export", new Note("last"), JobLab.Token)));
        Assert.Single(ids.Distinct());
    }

    [Fact]
    public async Task A_retry_and_a_fresh_submission_wait_for_the_other_job()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, release.Task));
        var instance = await lab.StartAsync();
        var control = instance.Services.GetRequiredService<IJobControl>();
        var failed = await instance.StartJobAsync("export", new Note("A100 fail"), Ada);
        await lab.WaitForAsync(failed, "failed");
        var active = await instance.StartJobAsync("export", new Note("A100"), Ada);

        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => ChangeAsync(work => { control.Retry(work, failed, "staff:1"); return Task.CompletedTask; })));
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => ChangeAsync(ResubmitAsync)));
        Assert.Equal(["failed"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE id = $1 AND resubmitted_as IS NULL", failed));
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        release.SetResult();
        await lab.WaitForAsync(active, "succeeded");
        await ChangeAsync(work => { control.Retry(work, failed, "staff:1"); return Task.CompletedTask; });
        await Eventually.PassesAsync(async () => Assert.Equal(["failed 2"], await lab.ListAsync("SELECT state, attempt FROM portaqor.job WHERE id = $1", failed)));
        await ChangeAsync(ResubmitAsync);
        Assert.Equal(3L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        async Task ResubmitAsync(UnitOfWork work) =>
            await control.ResubmitAsync(work, failed, await lab.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", failed), "staff:1", JobLab.Token);

        async Task ChangeAsync(Func<UnitOfWork, Task> add)
        {
            var work = instance.Units.Begin();
            await add(work);
            await work.CommitAsync(JobLab.Token);
        }
    }

    [Fact]
    public async Task A_schedule_leaves_a_run_out_while_a_contact_runs_the_same_job()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Export(p, release.Task);
            p.Schedule("often", "* * * * *", "UTC").Starts("export", new Note("A100")).MissedRuns(Missed.RunOnce).OnSites("customers");
        });
        var instance = await lab.StartAsync(new JobInstanceOptions { Times = Fast });
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")));
        // A real minute can begin at any time, so the due time is far away until the test wants it.
        await lab.ExecuteAsync("UPDATE portaqor.schedule SET next_due_at = now() + interval '1 day'");
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        var other = await instance.StartJobAsync("export", new Note("A100"), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.schedule SET next_due_at = date_trunc('minute', now())");
        await Eventually.PassesAsync(async () => Assert.Contains("overlap", await lab.ListAsync("SELECT outcome FROM portaqor.schedule_run")));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL"));

        // By hand neither.
        var work = instance.Units.Begin();
        instance.Services.GetRequiredService<IJobControl>().RunSchedule(work, "often");
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => work.CommitAsync(JobLab.Token)));
        release.SetResult();
        await lab.WaitForAsync(other, "succeeded");
        // Each due time runs once, and this can still be the same minute.
        await lab.ExecuteAsync("DELETE FROM portaqor.schedule_run");
        await lab.ExecuteAsync("UPDATE portaqor.schedule SET next_due_at = date_trunc('minute', now())");
        await Eventually.PassesAsync(async () => Assert.NotEqual(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE originator_kind = 'schedule' AND state = 'succeeded' AND single_key IS NOT NULL")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_calling_system_ends_its_event_with_the_running_job_only_when_it_may_watch_it(bool mayWatch)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("import").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems()))
            .Watch(mayWatch ? Rule.Any(Rule.Owner(), Rule.Systems()) : Rule.Owner()).OneAtATime(_ => "all").Handle(async (_, _, _) =>
            {
                await release.Task;
                return new Answer("");
            }));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("import", new Note(""), Ada);
        var erp = instance.Call(originator: new Originator(OriginatorKind.System, Name: "erp"));
        if (mayWatch) Assert.Equal(id, await erp.Jobs.StartAsync("import", new Note(""), JobLab.Token));
        else Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => erp.Jobs.StartAsync("import", new Note(""), JobLab.Token)));
        release.SetResult();
        await lab.WaitForAsync(id, "succeeded");
        Assert.NotEqual(id, await erp.Jobs.StartAsync("import", new Note(""), JobLab.Token));
    }

    /// <summary>As 1.1.1 stores a job: without the columns that it does not know.</summary>
    private static async Task<Guid> StoreAsOlderAsync(JobLab lab, string text, string state = "queued")
    {
        var id = Guid.CreateVersion7();
        await lab.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, reference, input, state, attempt, worker_id, lease_until)
            VALUES ($1, 'main', 'customers', 'export', 1, 'contact', $2, 'x', jsonb_build_object('text', $3::text), $4, CASE $4 WHEN 'running' THEN 1 ELSE 0 END,
                CASE $4 WHEN 'running' THEN gen_random_uuid() END, CASE $4 WHEN 'running' THEN now() + interval '1 hour' END)
            """,
            id, Ada, text, state);
        return id;
    }

    /// <summary>A worker of this version that looks after the type. A lab writes no rows of instances.</summary>
    private static Task<int> AddWorkerAsync(JobLab lab) => lab.ExecuteAsync(
        "INSERT INTO portaqor.instance (id, name, version, roles, single_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    public async Task A_start_finds_the_job_that_an_older_instance_stored(string state)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, Task.CompletedTask));
        var other = await StoreAsOlderAsync(lab, "B200", state);
        var old = await StoreAsOlderAsync(lab, "A100", state);
        // Nothing else of this instance runs, so only the start itself can look.
        var instance = lab.Add();

        Assert.Equal(old, await instance.Call(Ada).Jobs.StartAsync("export", new Note("A100"), JobLab.Token));
        Assert.Equal(ErrorCode.Conflict, await CodeAsync(() => instance.Call(Ben).Jobs.StartAsync("export", new Note("B200"), JobLab.Token)));
        Assert.Equal([$"{other} True", $"{old} True"], await lab.ListAsync("SELECT id, single_checked AND single_key IS NOT NULL FROM portaqor.job ORDER BY id"));
    }

    [Fact]
    public async Task Jobs_of_an_older_instance_with_one_key_run_one_after_the_other()
    {
        var (running, most) = (0, 0);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(input => input.Text == "free" ? null : input.Text)
            .Handle(async (_, input, stop) =>
            {
                if (input.Text != "free") most = Math.Max(most, Interlocked.Increment(ref running));
                await Task.Delay(TimeSpan.FromSeconds(0.3), stop);
                if (input.Text != "free") Interlocked.Decrement(ref running);
                return new Answer(input.Text);
            }));
        foreach (var text in new[] { "A100", "free", "A100", "free", "A100" }) await StoreAsOlderAsync(lab, text);
        await lab.StartAsync();
        // One that could not run yet waits for up to half a minute.
        for (var ended = 1; ended <= 3; ended++)
        {
            await Eventually.PassesAsync(async () => Assert.True(await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded' AND input->>'text' = 'A100'") >= ended));
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '1 second' WHERE state = 'queued'");
        }

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 5"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.Equal(1, most);
        Assert.Equal(["0 0"], await lab.ListAsync("SELECT max(failures), count(*) FILTER (WHERE NOT single_checked) FROM portaqor.job"));
        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE single_key IS NULL"));
    }

    [Fact]
    public async Task A_job_of_an_older_instance_waits_until_a_worker_knows_that_it_is_the_only_one()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, release.Task));
        const string Free = "SELECT run_after <= now() FROM portaqor.job WHERE id = $1";
        // Nobody who could look is there, so nobody waits.
        Assert.True(await lab.ScalarAsync<bool>(Free, await StoreAsOlderAsync(lab, "early")));
        await AddWorkerAsync(lab);
        var instance = lab.Add();
        var first = await instance.StartJobAsync("export", new Note("A100"), Ben);
        Assert.True(await lab.ScalarAsync<bool>(Free, first));

        // An older worker would claim them at once.
        var (second, alone) = (await StoreAsOlderAsync(lab, "A100"), await StoreAsOlderAsync(lab, "C300"));
        Assert.False(await lab.ScalarAsync<bool>(Free, second));
        Assert.False(await lab.ScalarAsync<bool>(Free, alone));
        await instance.StartAsync();
        await lab.WaitForAsync(first, "running");
        await lab.WaitForAsync(alone, "running");
        Assert.Equal(["queued 0 False False"], await lab.ListAsync("SELECT state, attempt, single_checked, run_after <= now() + interval '15 seconds' FROM portaqor.job WHERE id = $1", second));
        release.SetResult();
        await lab.WaitForAsync(second, "succeeded");
    }

    /// <summary>The page is full of older ones, and the running one was stored last. Only the claim looks: a sweep would come too late in the first moments.</summary>
    [Fact]
    public async Task A_claimed_job_waits_for_one_that_an_older_instance_runs_and_nobody_has_looked_at()
    {
        var ran = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(input => input.Text)
            .Handle((_, input, _) =>
            {
                Interlocked.Increment(ref ran);
                return Task.FromResult(new Answer(input.Text));
            }));
        await lab.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, reference, input, run_after)
            SELECT gen_random_uuid(), 'main', 'customers', 'export', 1, 'contact', $1, 'x', jsonb_build_object('text', 'other' || n), now() + interval '1 day' FROM generate_series(1, 250) n
            """,
            Ada);
        var waits = await StoreAsOlderAsync(lab, "A100");
        var runs = await StoreAsOlderAsync(lab, "A100", "running");
        await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { SweepEvery = TimeSpan.FromMinutes(5) } });

        await Eventually.PassesAsync(async () => Assert.Equal([$"{runs}"], await lab.ListAsync("SELECT id FROM portaqor.job WHERE single_key IS NOT NULL AND input->>'text' = 'A100'")));
        await Task.Delay(TimeSpan.FromSeconds(0.5), JobLab.Token);
        Assert.Equal(["queued 0"], await lab.ListAsync("SELECT state, failures FROM portaqor.job WHERE id = $1", waits));
        Assert.Equal(0, ran);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now(), worker_id = NULL, lease_until = NULL WHERE id = $1", runs);
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE id = $1", waits);
        await lab.WaitForAsync(waits, "succeeded");
    }

    /// <summary>The pause before the sweeps of leases is a minute, and an older instance claims a held job after half a minute.</summary>
    [Fact]
    public async Task A_worker_looks_at_the_jobs_of_older_instances_from_its_first_moment()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, Task.CompletedTask));
        await AddWorkerAsync(lab);
        var (first, second) = (await StoreAsOlderAsync(lab, "A100"), await StoreAsOlderAsync(lab, "A100"));
        await lab.StartAsync(new JobInstanceOptions { Times = JobLab.Short with { SweepAfterConnected = TimeSpan.FromMinutes(5) } });

        await lab.WaitForAsync(first, "succeeded");
        Assert.Equal("queued", await lab.StateAsync(second));
    }

    [Fact]
    public async Task Jobs_of_an_older_instance_take_no_more_slots_than_there_are()
    {
        var (running, most) = (0, 0);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).OneAtATime(input => input.Text)
            .Handle(async (_, input, stop) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMost(now);
                await Task.Delay(TimeSpan.FromSeconds(0.2), stop);
                Interlocked.Decrement(ref running);
                return new Answer(input.Text);
            }));
        for (var number = 0; number < 12; number++) await StoreAsOlderAsync(lab, $"job{number}");
        // The look at the keys takes longer than the next claims.
        await lab.ExecuteAsync("""
            CREATE FUNCTION portaqor.slow_look() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(0.5); RETURN NULL; END $$;
            CREATE TRIGGER slow_look BEFORE UPDATE OF single_checked ON portaqor.job FOR EACH STATEMENT EXECUTE FUNCTION portaqor.slow_look()
            """);
        await lab.StartAsync(new JobInstanceOptions
        {
            Times = JobLab.Short with { SweepEvery = TimeSpan.FromMinutes(5), PollEvery = TimeSpan.FromMilliseconds(5) },
            Settings = new Dictionary<string, string?> { ["Portaqor:Workers:Count"] = "2", ["Portaqor:Workers:RunningPerContact"] = "20", ["Portaqor:Workers:RunningPerSite"] = "20" },
        });

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 12"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.InRange(most, 1, 2);

        void InterlockedMost(int now)
        {
            for (var seen = most; now > seen && Interlocked.CompareExchange(ref most, now, seen) != seen; seen = most) { }
        }
    }

    [Fact]
    public async Task A_schedule_and_a_resubmission_see_the_job_of_an_older_instance()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Export(p, Task.CompletedTask);
            p.Schedule("often", "* * * * *", "UTC").Starts("export", new Note("A100")).OnSites("customers");
        });
        var instance = lab.Add();
        var old = await StoreAsOlderAsync(lab, "A100", "running");
        var control = instance.Services.GetRequiredService<IJobControl>();
        await control.PrepareScheduleAsync("often", JobLab.Token);
        Assert.Equal([$"{old} True"], await lab.ListAsync("SELECT id, single_key IS NOT NULL FROM portaqor.job"));
    }
}
