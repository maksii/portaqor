using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>Jobs with <c>Exclusive</c> in every way in which they begin and end. Operations beside them are in <c>ExclusiveCallTests</c>.</summary>
public sealed class ExclusiveTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _ends = new();
    private int _running;
    private int _most;

    /// <summary><c>key what</c>: <c>fail</c> fails for good, <c>wait</c> waits for an input, <c>quick</c> ends at once. All else runs until <see cref="End"/>.</summary>
    private async Task<Answer> RunAsync(JobContext context, Note input, CancellationToken stop)
    {
        if (input.Text.EndsWith("wait", StringComparison.Ordinal)) await context.WaitForAsync<Note>("go", TimeSpan.FromMinutes(5), stop);
        if (input.Text.EndsWith("fail", StringComparison.Ordinal)) throw new PermanentJobException("As asked.");
        var now = Interlocked.Increment(ref _running);
        for (var seen = _most; now > seen && Interlocked.CompareExchange(ref _most, now, seen) != seen; seen = _most) { }
        try
        {
            if (input.Text.EndsWith("quick", StringComparison.Ordinal)) await Task.Delay(50, stop);
            else await EndOf(input.Text).Task.WaitAsync(stop);
            return new Answer(input.Text);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private TaskCompletionSource EndOf(string text) => _ends.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private void End(string text) => EndOf(text).SetResult();

    /// <summary><c>finish</c> and <c>send</c> are refused, <c>print</c> queues, all under one name.</summary>
    private void Register(PortaqorBuilder p)
    {
        foreach (var (name, whenBusy) in new[] { ("finish", WhenBusy.Refuse), ("send", WhenBusy.Refuse), ("print", WhenBusy.Queue) })
        {
            p.Job<Note, Answer>(name).WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).Resubmittable().Attempts(2).Input<Note>("go")
                .Exclusive("order", input => input.Text is "free" ? null : input.Text.Split(' ')[0], whenBusy).Handle(RunAsync);
        }

        p.Job<Note, Answer>("other").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("invoice", input => input.Text.Split(' ')[0]).Handle(RunAsync);
    }

    private static async Task AssertBusyAsync(Func<Task> run)
    {
        var exception = await Assert.ThrowsAsync<PortaqorException>(run);
        Assert.Equal((ErrorCode.Conflict, "busy"), (exception.Code, exception.Reason));
    }

    private static Task<List<string>> LocksAsync(JobLab lab) => lab.ListAsync("SELECT environment, name, site, job_id FROM portaqor.exclusive_lock ORDER BY job_id");

    [Theory]
    [InlineData(WhenBusy.Queue, false)]
    [InlineData(WhenBusy.Refuse, true)]
    public async Task Two_jobs_can_wait_for_selection_but_only_one_imports_at_a_time(WhenBusy whenBusy, bool optional)
    {
        var uploads = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("upload").WithoutRecord("test").Allow(Rule.SignedIn())
            .Input<Note>("selection").Input<Note>("review").Exclusive("order", _ => "A100", whenBusy).ReleaseLockWhileWaiting("selection")
            .Handle(async (context, input, token) =>
            {
                await context.StepAsync("validate", (_, _) => Task.FromResult(Interlocked.Increment(ref uploads)), token);
                await context.ReportAsync(new JobProgress(30), token);
                if (optional) await context.TryWaitForAsync<Note>("selection", TimeSpan.FromHours(20), token);
                else await context.WaitForAsync<Note>("selection", TimeSpan.FromHours(20), token);
                if (input.Text == "first") await context.WaitForAsync<Note>("review", TimeSpan.FromHours(1), token);
                return await RunAsync(context, input, token);
            }));
        var first = await lab.StartAsync();
        var second = await lab.StartAsync();
        var a = await first.Call(Ada).Jobs.StartAsync("upload", new Note("first"), JobLab.Token);
        await lab.WaitForAsync(a, "waiting");
        Assert.Empty(await LocksAsync(lab));
        var b = await second.Call(Ada).Jobs.StartAsync("upload", new Note("second"), JobLab.Token);
        await lab.WaitForAsync(b, "waiting");
        Assert.Equal(2, uploads);
        Assert.Empty(await LocksAsync(lab));
        await first.Call(Ada).Jobs.SendInputAsync(a, "selection", new Note("one"), JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Equal(["review"], await lab.ListAsync("SELECT wait_name FROM portaqor.job WHERE id = $1", a)));
        Assert.Equal([$"main order customers {a}"], await LocksAsync(lab));
        if (optional) await lab.ExecuteAsync("UPDATE portaqor.job SET wait_continue_at = now() - interval '1 minute' WHERE id = $1", b);
        else await second.Call(Ada).Jobs.SendInputAsync(b, "selection", new Note("two"), JobLab.Token);
        await lab.WaitForAsync(b, "queued");
        await first.Call(Ada).Jobs.SendInputAsync(a, "review", new Note("yes"), JobLab.Token);
        await lab.WaitForAsync(a, "running");
        Assert.Equal("queued", await lab.StateAsync(b));
        End("first");
        await lab.WaitForAsync(a, "succeeded");
        await lab.WaitForAsync(b, "running");
        Assert.Equal([$"main order customers {b}"], await LocksAsync(lab));
        End("second");
        await lab.WaitForAsync(b, "succeeded");
        Assert.Equal((2, 1), (uploads, _most));
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task Cancelling_a_released_wait_never_steals_the_lock_but_cleanup_still_requires_it()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Register(p);
            p.Job<Note, Answer>("select").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", _ => "A100")
                .Input<Note>("go").ReleaseLockWhileWaiting().OnEnded((_, _, token) => EndOf("cleanup").Task.WaitAsync(token)).Handle(RunAsync);
        });
        // An older instance only announces that there is end work. It has no list of protected outcomes.
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'old', '1', '{Worker}', '{select}')");
        var api = await lab.StartAsync();
        var a = await api.Call(Ada).Jobs.StartAsync("select", new Note("A100 wait"), JobLab.Token);
        await lab.WaitForAsync(a, "waiting");
        var b = await api.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await lab.WaitForAsync(b, "running");
        await api.Call(Ada).Jobs.CancelAsync(a, JobLab.Token);
        await lab.WaitForAsync(a, "cancelled");
        var hook = await lab.ScalarAsync<Guid>("SELECT id FROM portaqor.job WHERE ends = $1", a);
        Assert.Equal("queued", await lab.StateAsync(hook));
        Assert.Equal([$"main order customers {b}"], await LocksAsync(lab));
        End("A100");
        await lab.WaitForAsync(hook, "running");
        Assert.Equal([$"main order customers {hook}"], await LocksAsync(lab));
        End("cleanup");
        await lab.WaitForAsync(hook, "succeeded");
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task Lost_workers_and_a_cleanup_retry_keep_the_same_key()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Register(p);
            p.Job<Note, Answer>("reserve").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", _ => "A100")
                .Attempts(1).EndAttempts(3).EndRetryDelays([TimeSpan.FromMinutes(5)])
                .OnEnded((context, _, _) => context.Attempt == 2 ? throw new IOException("Retry.") : Task.CompletedTask).Handle(RunAsync);
        });
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'old', '1', '{Worker}', '{reserve}')");
        var api = lab.Add();
        var id = await api.Call(Ada).Jobs.StartAsync("reserve", new Note("first"), JobLab.Token);
        var next = await api.Call(Ada).Jobs.StartAsync("print", new Note("A100 quick"), JobLab.Token);
        var hook = Guid.Empty;
        foreach (var lost in new[] { "reserve", "ended:reserve" })
        {
            await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 minute' WHERE job_type = $1", lost);
            await lab.ExecuteAsync(EngineSql.SweepLeases, false);
            hook = await lab.ScalarAsync<Guid>("SELECT id FROM portaqor.job WHERE ends = $1", id);
            Assert.Equal([$"main order customers {hook}"], await LocksAsync(lab));
            await AssertBusyAsync(() => api.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token));
        }

        await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(["queued 2"], await lab.ListAsync("SELECT state, failures FROM portaqor.job WHERE id = $1", hook)));
        Assert.Equal("queued", await lab.StateAsync(next));
        Assert.Equal([$"main order customers {hook}"], await LocksAsync(lab));
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE id = $1", hook);
        await lab.WaitForAsync(hook, "succeeded");
        await lab.WaitForAsync(next, "succeeded");
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task A_claim_does_not_look_up_the_same_locks_for_every_waiting_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.exclusive_lock (environment, key_hash, name, site, call_id, until, originator_kind, reference)
            SELECT 'main', int4send(i), 'order', 'customers', gen_random_uuid(), now() + interval '1 hour', 'system', 'test'
              FROM generate_series(1, 80) i;
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, reference, input,
                                      run_after, lock_checked, single_checked, lock_name, lock_hash)
            SELECT gen_random_uuid(), 'main', 'customers', 'print', 1, 'contact', gen_random_uuid(), i::text, '{}',
                   now() - interval '30 seconds' + interval '1 ms' * i, true, true, 'order', int4send(CASE WHEN i <= 10000 THEN 1 + i % 80 ELSE i END)
              FROM generate_series(1, 10008) i;
            ANALYZE portaqor.job;
            ANALYZE portaqor.exclusive_lock
            """);
        // Exercise the prepared claim used by a busy worker. The last eight jobs need locks of their own.
        var plan = await lab.ScalarAsync<string>("SET plan_cache_mode = force_generic_plan; PREPARE claim AS " + EngineSql.Claim + """
            ;
            EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON)
            EXECUTE claim(8, gen_random_uuid(), '{main}', '{customers}', '{40}', '{print}', '{1}', '{1}', '{40}', 2, 3, interval '40 seconds', 3, 2, 2, '{}')
            """);
        using var document = JsonDocument.Parse(plan!, new JsonDocumentOptions { MaxDepth = 500 });
        var root = document.RootElement[0].GetProperty("Plan");
        var blocks = root.GetProperty("Shared Hit Blocks").GetInt32() + root.GetProperty("Shared Read Blocks").GetInt32();
        TestContext.Current.TestOutputHelper!.WriteLine($"The claim used {blocks} blocks.");
        Assert.Equal(8L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'running' AND reference::int > 10000"));
        Assert.InRange(blocks, 1, 5000);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task A_released_job_with_its_own_lock_can_resume_even_when_many_locks_are_held(int otherLocks)
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.exclusive_lock (environment, key_hash, name, site, call_id, until, originator_kind, reference)
            SELECT 'main', int4send(i), 'order', 'customers', gen_random_uuid(), now() + interval '1 hour', 'system', 'test'
              FROM generate_series(1, $1) i
            """, otherLocks);
        var page = lab.Add();
        var blocked = await page.Call(Ada).Jobs.StartAsync("print", new Note("A100"), JobLab.Token);
        var holder = await page.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await lab.ExecuteAsync("UPDATE portaqor.job SET released = true");
        // Even when staff release both, only the one that has the lock may run.
        string[] types = ["finish", "print"];
        int[] versions = [1, 1];
        Assert.Equal(holder, await lab.ScalarAsync<Guid>(EngineSql.ClaimPaused, 8, Guid.NewGuid(), types, versions, versions, JobLab.Short.Lease, "{}"));
        Assert.Equal("queued", await lab.StateAsync(blocked));
    }

    [Fact]
    public async Task The_oldest_ready_upload_goes_first_even_when_it_is_another_sites_turn()
    {
        var seen = new ConcurrentQueue<string>();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("print").WithoutRecord("test").Allow(Rule.SignedIn())
            .Exclusive("order", _ => "A100", WhenBusy.Queue).Handle((_, input, _) =>
            {
                seen.Enqueue(input.Text);
                return Task.FromResult(new Answer(input.Text));
            }));
        var worker = lab.Add(new JobInstanceOptions { Workers = 1 });
        await lab.ExecuteAsync("INSERT INTO portaqor.job_turn (environment, site, last_started_at) VALUES ('main', 'customers', now())");
        var first = await worker.Call(Ada).Jobs.StartAsync("print", new Note("first"), JobLab.Token);
        var second = await worker.Call(Guid.NewGuid(), "partners").Jobs.StartAsync("print", new Note("second"), JobLab.Token);
        Assert.NotEqual(first, second);

        await worker.StartAsync();
        await lab.WaitForAsync(first, "succeeded");
        await lab.WaitForAsync(second, "succeeded");
        Assert.Equal(["first", "second"], seen);
    }

    [Fact]
    public async Task Of_two_job_types_on_two_instances_one_runs_and_the_key_is_free_after_its_end()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var (first, second) = (await lab.StartAsync(), await lab.StartAsync());

        var starts = await Task.WhenAll(Enumerable.Range(0, 12).Select(async number =>
        {
            try
            {
                return await (number % 2 == 0 ? first : second).Call(Guid.NewGuid()).Jobs.StartAsync(number % 4 < 2 ? "finish" : "send", new Note("A100"), JobLab.Token);
            }
            catch (PortaqorException exception) when (exception is { Code: ErrorCode.Conflict, Reason: "busy" })
            {
                return (Guid?)null;
            }
        }));
        var id = Assert.Single(starts.OfType<Guid>());
        Assert.Equal([$"main order customers {id}"], await LocksAsync(lab));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        // The rows belong to the environment, so its other sites are kept away too. Another key, name or environment has nothing to do with it.
        await AssertBusyAsync(() => first.Call(Ada, "partners").Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        await first.Call(Ada).Jobs.StartAsync("send", new Note("B200"), JobLab.Token);
        await first.Call(Ada).Jobs.StartAsync("other", new Note("A100 invoice"), JobLab.Token);
        await first.Call(Ada, "shop").Jobs.StartAsync("send", new Note("A100"), JobLab.Token);
        foreach (var _ in new int[2]) await first.Call(Ada).Jobs.StartAsync("send", new Note("free"), JobLab.Token);

        End("A100");
        await lab.WaitForAsync(id, "succeeded");
        await second.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token);
        foreach (var text in new[] { "B200", "A100 invoice", "free" }) End(text);
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 7"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task A_job_whose_type_is_switched_off_keeps_nobody_back_and_takes_the_key_again_when_it_runs()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var on = await lab.StartAsync();
        var waits = await on.Call(Ada).Jobs.StartAsync("finish", new Note("B200 wait"), JobLab.Token);
        await lab.WaitForAsync(waits, "waiting");
        await on.StopAsync();
        var before = lab.Add();
        var queued = await before.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        var cancelled = await before.Call(Ada).Jobs.StartAsync("finish", new Note("C300"), JobLab.Token);
        // Stored by an instance with the type, so it waits behind one that nobody runs.
        var behind = await before.Call(Ada).Jobs.StartAsync("print", new Note("C300 quick"), JobLab.Token);
        Assert.Equal(3, (await LocksAsync(lab)).Count);

        var off = await lab.StartAsync(FinishIsOff());
        await lab.WaitForAsync(behind, "succeeded");
        await lab.WaitForAsync(await off.Call(Ada).Jobs.StartAsync("send", new Note("B200 quick"), JobLab.Token), "succeeded");
        var holder = await off.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token);
        await lab.WaitForAsync(holder, "running");
        Assert.Equal(["queued", "queued", "waiting"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE job_type = 'finish' ORDER BY 1"));

        // Staff can still end one, and that touches the lock of nobody else.
        var work = off.Units.Begin();
        off.Services.GetRequiredService<IJobControl>().Cancel(work, cancelled, "staff:1");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(cancelled, "cancelled");
        Assert.Equal([$"main order customers {holder}"], await LocksAsync(lab));

        // The type is back: its jobs wait their turn and then run alone.
        var back = await lab.StartAsync();
        await back.Call(Ada).Jobs.SendInputAsync(waits, "go", new Note("go"), JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Contains($"main order customers {waits}", await LocksAsync(lab)));
        Assert.Equal(["queued"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE id = $1", queued));
        await AssertBusyAsync(() => off.Call(Ada).Jobs.StartAsync("send", new Note("B200"), JobLab.Token));
        End("B200 wait");
        await lab.WaitForAsync(waits, "succeeded");
        End("A100");
        await lab.WaitForAsync(holder, "succeeded");
        await lab.WaitForAsync(queued, "succeeded");
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task A_job_keeps_its_key_while_it_runs_or_another_instance_still_offers_its_type()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var on = await lab.StartAsync();
        var runs = await on.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await lab.WaitForAsync(runs, "running");
        var off = await lab.StartAsync(FinishIsOff());
        await AssertBusyAsync(() => off.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        End("A100");
        await lab.WaitForAsync(runs, "succeeded");
        await on.StopAsync();

        // The lab writes no rows of instances. This one has the settings from before.
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, lock_types) VALUES (gen_random_uuid(), 'old', '1.1.2', '{Worker}', '{finish}')");
        var queued = await lab.Add().Call(Ada).Jobs.StartAsync("finish", new Note("B200"), JobLab.Token);
        await AssertBusyAsync(() => off.Call(Ada).Jobs.StartAsync("send", new Note("B200"), JobLab.Token));
        Assert.Equal([$"main order customers {queued}"], await LocksAsync(lab));
        await lab.ExecuteAsync("UPDATE portaqor.instance SET stopped_at = now()");
        await lab.WaitForAsync(await off.Call(Ada).Jobs.StartAsync("send", new Note("B200 quick"), JobLab.Token), "succeeded");
        Assert.Equal(["queued"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE id = $1", queued));
    }

    private static JobInstanceOptions FinishIsOff() => new() { Settings = new Dictionary<string, string?> { ["Portaqor:Disabled"] = "finish" } };

    [Fact]
    public async Task Queued_jobs_run_one_after_the_other_and_keep_nobody_else_back()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var (first, second) = (await lab.StartAsync(new JobInstanceOptions { Workers = 2 }), await lab.StartAsync(new JobInstanceOptions { Workers = 2 }));
        var holder = await first.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await lab.WaitForAsync(holder, "running");
        var waiting = new List<Guid>();
        for (var number = 0; number < 8; number++) waiting.Add(await (number % 2 == 0 ? first : second).Call(Guid.NewGuid()).Jobs.StartAsync("print", new Note("A100 quick"), JobLab.Token));
        // Behind all of them in the queue.
        var free = await first.Call(Guid.NewGuid()).Jobs.StartAsync("print", new Note("B200 quick"), JobLab.Token);
        await lab.WaitForAsync(free, "succeeded");
        Assert.Equal(["queued 0 8"], await lab.ListAsync("SELECT state, attempt, count(*) FROM portaqor.job WHERE id = ANY ($1) GROUP BY 1, 2", waiting.ToArray()));

        _most = 0;
        End("A100");
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 10"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.Equal(1, _most);
        Assert.Equal(["1"], await lab.ListAsync("SELECT DISTINCT attempt FROM portaqor.job"));
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task A_job_keeps_its_key_while_it_waits_and_tries_again_and_every_end_frees_it()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var worker = await lab.StartAsync();
        var waits = await worker.Call(Ada).Jobs.StartAsync("finish", new Note("A100 wait"), JobLab.Token);
        await lab.WaitForAsync(waits, "waiting");
        await AssertBusyAsync(() => worker.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        // Without a worker: the database frees it.
        await worker.Call(Ada).Jobs.CancelAsync(waits, JobLab.Token);
        Assert.Empty(await LocksAsync(lab));

        // Its worker is gone, first with another attempt left and then without one.
        var lost = await worker.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await lab.WaitForAsync(lost, "running");
        await worker.StopAsync();
        const string Lose = "UPDATE portaqor.job SET state = 'running', attempt = $2, failures = $2 - 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1";
        await lab.ExecuteAsync(Lose, lost, 1);
        var api = lab.Add();
        await AssertBusyAsync(() => api.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal("running 2", (await lab.ListAsync("SELECT state, attempt FROM portaqor.job WHERE id = $1", lost)).Single()));
        await AssertBusyAsync(() => api.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        await lab.ExecuteAsync(Lose, lost, 2);
        await lab.WaitForAsync(lost, "failed");
        Assert.Empty(await LocksAsync(lab));
        var next = await api.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token);

        // Staff may try the failed one again. It waits like a queued one.
        var control = api.Services.GetRequiredService<IJobControl>();
        var work = api.Units.Begin();
        control.Retry(work, lost, "staff");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(next, "running");
        await Task.Delay(500, JobLab.Token);
        Assert.Equal("queued", await lab.StateAsync(lost));
        End("A100");
        await lab.WaitForAsync(lost, "succeeded");
        Assert.Empty(await LocksAsync(lab));
    }

    [Fact]
    public async Task Every_write_of_a_job_that_lost_its_lease_is_refused_before_another_one_has_the_key()
    {
        var outcomes = new ConcurrentQueue<string>();
        var clock = new FrozenClock();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("finish").WithoutRecord("test").Allow(Rule.SignedIn()).Exclusive("order", input => input.Text)
            .Handle(async (context, _, _) =>
            {
                // The process stands still for longer than the lease and then goes on with its next line.
                clock.Skip(TimeSpan.FromMinutes(2));
                try
                {
                    // Every request to Dataverse passes the same gate.
                    await context.Call.Gate.PassAsync(CancellationToken.None);
                    outcomes.Enqueue("written");
                }
                catch (JobLostException)
                {
                    outcomes.Enqueue("refused");
                }

                return new Answer("");
            }));
        var instance = await lab.StartAsync(new JobInstanceOptions { Time = clock, Times = new EngineTimes() });
        await instance.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        await Eventually.TrueAsync(() => !outcomes.IsEmpty, what: "the write");
        Assert.Equal(["refused"], outcomes);
    }

    [Fact]
    public async Task Starts_in_one_unit_of_work_and_a_race_of_two_units_give_one_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = lab.Add();
        var (ada, ben) = (instance.Call(Ada), instance.Call(Guid.NewGuid()));
        var (work, other) = (instance.Units.Begin(), instance.Units.Begin());
        var id = await ada.InUnitOfWorkAsync(work, async () =>
        {
            var first = await ada.Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
            // Now, and not at the end of the handler, when its commit would fail.
            await AssertBusyAsync(() => ada.Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
            await ada.Jobs.StartAsync("print", new Note("A100"), JobLab.Token);
            return first;
        });
        await ben.InUnitOfWorkAsync(other, () => ben.Jobs.StartAsync("send", new Note("A100"), JobLab.Token));
        await work.CommitAsync(JobLab.Token);
        await AssertBusyAsync(() => other.CommitAsync(JobLab.Token));
        Assert.Equal(["finish", "print"], await lab.ListAsync("SELECT job_type FROM portaqor.job ORDER BY 1"));
        Assert.Equal([$"main order customers {id}"], await LocksAsync(lab));
    }

    [Fact]
    public async Task A_schedule_leaves_a_run_out_or_queues_it_and_a_run_by_hand_is_a_conflict()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            Register(p);
            p.Schedule("refused", "* * * * *", "UTC").Starts("finish", new Note("A100")).OnSites("customers");
            p.Schedule("queued", "* * * * *", "UTC").Starts("print", new Note("A100")).OnSites("customers");
        });
        var fast = new JobInstanceOptions { Times = JobLab.Short with { RegisterSchedulesEvery = TimeSpan.FromSeconds(0.1) } };
        var worker = await lab.StartAsync(fast);
        var holder = await worker.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token);
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule WHERE next_due_at IS NOT NULL")));
        await lab.ExecuteAsync("UPDATE portaqor.schedule SET next_due_at = date_trunc('minute', now())");
        await Eventually.PassesAsync(async () => Assert.Equal(
            ["queued started", "refused overlap"], await lab.ListAsync("SELECT DISTINCT name, outcome FROM portaqor.schedule_run ORDER BY 1")));
        await AssertBusyAsync(() => ByHandAsync("refused"));
        Assert.Equal(["print True True"], await lab.ListAsync("SELECT job_type, lock_hash IS NOT NULL, lock_checked FROM portaqor.job WHERE originator_kind = 'schedule'"));

        await worker.StopAsync();
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now(), worker_id = NULL, lease_until = NULL WHERE finished_at IS NULL");
        var run = await ByHandAsync("refused");
        Assert.NotEqual(holder, run);
        Assert.Equal([$"main order customers {run}"], await LocksAsync(lab));

        async Task<Guid> ByHandAsync(string name)
        {
            var control = worker.Services.GetRequiredService<IJobControl>();
            await control.PrepareScheduleAsync(name, JobLab.Token);
            var work = worker.Units.Begin();
            var id = control.RunSchedule(work, name);
            await work.CommitAsync(JobLab.Token);
            return id;
        }
    }

    [Fact]
    public async Task Staff_who_submit_a_job_again_get_a_conflict_while_other_work_has_the_key()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = await lab.StartAsync();
        var failed = await instance.Call(Ada).Jobs.StartAsync("finish", new Note("A100 fail"), JobLab.Token);
        await lab.WaitForAsync(failed, "failed");
        await instance.Call(Ada).Jobs.StartAsync("send", new Note("A100"), JobLab.Token);
        await AssertBusyAsync(async () =>
        {
            var work = instance.Units.Begin();
            await instance.Services.GetRequiredService<IJobControl>()
                .ResubmitAsync(work, failed, await lab.ScalarAsync<int>("SELECT revision::int FROM portaqor.job WHERE id = $1", failed), "staff", JobLab.Token);
            await work.CommitAsync(JobLab.Token);
        });
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE id = $1 AND resubmitted_as IS NULL", failed));
    }

    /// <summary>As an instance stores a job that does not know the rule.</summary>
    private static async Task<Guid> StoreAsOlderAsync(JobLab lab, string type, string text, string state = "queued", bool isSingleChecked = false)
    {
        var id = Guid.CreateVersion7();
        await lab.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, reference, input, state, attempt, worker_id, lease_until, single_checked)
            VALUES ($1, 'main', 'customers', $2, 1, 'contact', $3, 'x', jsonb_build_object('text', $4::text), $5, CASE $5 WHEN 'running' THEN 1 ELSE 0 END,
                CASE $5 WHEN 'running' THEN gen_random_uuid() END, CASE $5 WHEN 'running' THEN now() + interval '1 hour' END, $6)
            """,
            id, type, Ada, text, state, isSingleChecked);
        return id;
    }

    [Fact]
    public async Task A_running_job_of_an_older_instance_keeps_new_work_away()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var old = await StoreAsOlderAsync(lab, "send", "A100", "running");
        // Nothing else of this instance runs, so only the start itself can look.
        var instance = lab.Add();
        await AssertBusyAsync(() => instance.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token));
        Assert.Equal([$"main order customers {old}"], await LocksAsync(lab));

        // The older instance ends it. It knows nothing of the lock.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now(), worker_id = NULL, lease_until = NULL WHERE id = $1", old);
        await instance.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
    }

    /// <summary>Such an instance can know <c>OneAtATime</c> and not <c>Exclusive</c>: the application got the rule later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_jobs_of_an_older_instance_wait_for_a_look_and_then_run_one_after_the_other(bool isSingleChecked)
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, lock_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{finish,send,print}')");
        foreach (var type in new[] { "finish", "send", "finish", "print" }) await StoreAsOlderAsync(lab, type, "A100 quick", isSingleChecked: isSingleChecked);
        await StoreAsOlderAsync(lab, "send", "free", isSingleChecked: isSingleChecked);
        // An older worker would claim them at once.
        Assert.Equal(5L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE run_after > now() + interval '20 seconds'"));
        await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(["running 1", "succeeded 4"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1 ORDER BY 1")));
        End("free");
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded 5"], await lab.ListAsync("SELECT state, count(*) FROM portaqor.job GROUP BY 1")));
        Assert.Equal(["0 0 1"], await lab.ListAsync("SELECT max(failures), count(*) FILTER (WHERE NOT lock_checked), count(*) FILTER (WHERE lock_hash IS NULL) FROM portaqor.job"));
        // The one with "free" ran beside them.
        Assert.InRange(_most, 1, 2);
    }

    /// <summary>An older instance claims without looking at locks. The database does it.</summary>
    [Fact]
    public async Task A_claim_that_knows_no_locks_leaves_a_busy_job_in_the_queue()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = lab.Add();
        var holder = await instance.Call(Ada).Jobs.StartAsync("finish", new Note("A100"), JobLab.Token);
        var queued = await instance.Call(Ada).Jobs.StartAsync("print", new Note("A100"), JobLab.Token);
        const string Claim = "UPDATE portaqor.job SET state = 'running', attempt = attempt + 1, worker_id = gen_random_uuid(), lease_until = now() + interval '1 hour' WHERE id = $1";
        Assert.Equal(0, await lab.ExecuteAsync(Claim, queued));
        Assert.Equal(1, await lab.ExecuteAsync(Claim, holder));
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now(), worker_id = NULL, lease_until = NULL WHERE id = $1", holder);
        Assert.Equal(1, await lab.ExecuteAsync(Claim, queued));
    }

    private sealed class FrozenClock : TimeProvider
    {
        private long _skipped;

        public void Skip(TimeSpan time) => Interlocked.Add(ref _skipped, (long)(time.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _skipped);
    }
}
