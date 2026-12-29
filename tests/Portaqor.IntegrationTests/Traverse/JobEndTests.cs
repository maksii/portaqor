using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary><c>OnEnded</c> and <c>NotifyStarter</c>: what runs after the end of a job, in every way in which a job ends.</summary>
public sealed class JobEndTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>Everything that the hook saw, one line for each run.</summary>
    private readonly ConcurrentQueue<string> _seen = new();
    private readonly ConcurrentQueue<JobStop> _stops = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Register(PortaqorBuilder p) => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval").Attempts(1).TimeLimit(TimeSpan.FromSeconds(1.5))
        .NotifyStarter()
        .OnEnded((context, input, cancellationToken) =>
        {
            var reserved = context.TryGetStep<int>("reserve", out var id) ? $"{id}" : "nothing";
            _seen.Enqueue($"{input.Text}: {context.Outcome} {context.Code ?? "-"} {context.Reason ?? "-"} {reserved} {context.StartedBy.ContactId == Ada} {context.Originator.Kind}");
            return context.StepAsync("release", (_, _) => Task.CompletedTask, cancellationToken);
        })
        .Handle(async (context, input, cancellationToken) =>
        {
            await context.StepAsync("reserve", (_, _) => Task.FromResult(42), cancellationToken);
            switch (input.Text)
            {
                case "part":
                    context.PartlySucceeded([new ItemFailure(1, "Missing")]);
                    break;
                case "fails":
                    throw new PermanentJobException("The order is closed.") { Reason = "order_closed" };
                case "waits":
                    await context.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(5), cancellationToken);
                    break;
                case "late":
                    await context.WaitForAsync<Note>("approval", TimeSpan.FromSeconds(1), cancellationToken);
                    break;
                case "works":
                    _started.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _stops.Enqueue(context.StopReason);
                        throw;
                    }

                    break;
            }

            return new Answer("done");
        });

    /// <summary>A lab writes no rows of instances.</summary>
    private async Task<JobLab> CreateAsync()
    {
        var lab = await JobLab.CreateAsync(postgres, Register);
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        return lab;
    }

    private static Task<List<string>> NoticesAsync(JobLab lab) => lab.ListAsync(
        "SELECT concat_ws(' ', message_type, payload->>'state', payload->>'code', payload->>'reason', payload->>'type') FROM portaqor.notification WHERE contacts = ARRAY[$1]::uuid[]", Ada);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_notice_alone_does_not_read_input_or_finished_steps(bool restrictOutcomes)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            var job = p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn());
            if (restrictOutcomes)
                job.OnEnded([JobEnd.Failed], (_, _, _) => throw new InvalidOperationException("Only a failure."))
                    .NotifyStarter(new JobNoticeOptions { Outcomes = [JobEnd.Failed] });
            else
                job.NotifyStarter();
            job.Handle((_, _, _) => Task.FromResult(new Answer("")));
        });
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var id = await lab.Add().StartJobAsync("export", new Note(""), Ada);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms)
            SELECT $1, i::text, 1, to_jsonb(repeat('x', 16384)), 1 FROM generate_series(1, 128) i
            """, id);
        await lab.ExecuteAsync("""
            UPDATE portaqor.job SET attempt = 1, state = 'succeeded', finished_at = now(), input = jsonb_build_object('text', repeat('x', 524288)) WHERE id = $1
            """, id);
        var bytes = 0;
        await using var counter = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer => Interlocked.Add(ref bytes, answer.Length),
        };
        await lab.StartAsync(new JobInstanceOptions { Port = counter.Port });
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        if (restrictOutcomes) Assert.Empty(await NoticesAsync(lab));
        else Assert.Equal(["job.ended succeeded export"], await NoticesAsync(lab));
        TestContext.Current.TestOutputHelper!.WriteLine($"PostgreSQL sent {bytes} bytes to the worker.");
        Assert.InRange(bytes, 1, 256 * 1024);
    }

    [Theory]
    [InlineData("succeeds", "Succeeded - - 42", "job.ended succeeded export")]
    [InlineData("part", "PartlySucceeded - - 42", "job.ended partly_succeeded export")]
    [InlineData("fails", "Failed failed order_closed 42", "job.ended failed failed order_closed export")]
    [InlineData("late", "Failed input_deadline - 42", "job.ended failed input_deadline export")]
    [InlineData("works", "Failed time_limit - 42", "job.ended failed time_limit export")]
    public async Task The_work_after_the_end_sees_how_the_job_ended_and_what_it_had_done(string text, string seen, string notice)
    {
        await using var lab = await CreateAsync();
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("export", new Note(text), Ada);

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal([$"{text}: {seen} True System"], _seen);
        Assert.Equal([notice], await NoticesAsync(lab));
        if (text is "works") Assert.Equal([JobStop.TimeLimit], _stops);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("waiting")]
    [InlineData("running")]
    public async Task A_cancelled_job_is_cleaned_up_wherever_it_was(string state)
    {
        await using var lab = await CreateAsync();
        var api = lab.Add();
        if (state is not "queued") await lab.StartAsync();
        var id = await api.StartJobAsync("export", new Note(state is "running" ? "works" : "waits"), Ada);
        if (state is "running") await _started.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);
        else await lab.WaitForAsync(id, state);

        await api.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        await lab.WaitForAsync(id, "cancelled");
        if (state is "queued") await lab.StartAsync();

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        var line = Assert.Single(_seen);
        Assert.Contains($": Cancelled - - {(state is "queued" ? "nothing" : "42")} True", line, StringComparison.Ordinal);
        Assert.Single(await NoticesAsync(lab));
        if (state is "running") Assert.Equal([JobStop.Cancelled], _stops);
    }

    [Fact]
    public async Task Before_the_instance_has_announced_its_end_hooks_a_cancellation_is_unavailable()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = lab.Add(new JobInstanceOptions { Services = services => services.AddSingleton<IInstance, Instance>() });
        var id = await instance.StartJobAsync("export", new Note("queued"), Ada);

        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token));
        Assert.Equal(ErrorCode.Unavailable, refusal.Code);
        var control = instance.Services.GetRequiredService<IJobControl>();
        Assert.Equal(ErrorCode.Unavailable, Assert.Throws<PortaqorException>(() => control.Cancel(instance.Units.Begin(), id, "staff:1")).Code);
        Assert.Equal("queued", await lab.StateAsync(id));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        ((Instance)instance.Services.GetRequiredService<IInstance>()).SetAnnounced();

        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        Assert.Equal("cancelled", await lab.StateAsync(id));
        Assert.Equal(["queued"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id));
    }

    [Fact]
    public async Task Before_the_worker_has_announced_its_end_hooks_it_must_not_end_a_lost_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var instance = lab.Add(new JobInstanceOptions
        {
            Times = JobLab.Short with { SweepAfterConnected = TimeSpan.Zero },
            Services = services => services.AddSingleton<IInstance, Instance>(),
        });
        var id = await instance.StartJobAsync("export", new Note("lost"), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 minute' WHERE id = $1", id);

        await instance.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(1), JobLab.Token);
        Assert.Equal("running", await lab.StateAsync(id));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        ((Instance)instance.Services.GetRequiredService<IInstance>()).SetAnnounced();

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal(["job.ended failed worker_lost export"], await NoticesAsync(lab));
    }

    [Fact]
    public async Task Retention_waits_for_the_hook_and_the_notice()
    {
        await using var lab = await CreateAsync();
        var instance = lab.Add();
        var id = await instance.StartJobAsync("export", new Note("queued"), Ada);
        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - interval '1 year' WHERE id = $1", id);
        var sweep = new TableRetention(instance.Database, instance.Settings.Retention, TableRetention.Tables.Single(table => table.Name == "job"));

        await sweep.RunBatchAsync(JobLab.Token);
        Assert.Equal("cancelled", await lab.StateAsync(id));
        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Single(_seen);
        Assert.Equal(["job.ended cancelled export"], await NoticesAsync(lab));
        await sweep.RunBatchAsync(JobLab.Token);
        Assert.Null(await lab.StateAsync(id));
    }

    [Theory]
    [InlineData(FailureDisclosure.CodeOnly, true, "-", "job.ended failed failed export")]
    [InlineData(FailureDisclosure.ReasonOnly, true, "old_reason", "job.ended failed failed old_reason export")]
    [InlineData(FailureDisclosure.Full, false, "old_reason", "job.ended failed failed export")]
    public async Task A_stricter_policy_also_covers_reasons_stored_by_an_older_worker(FailureDisclosure policy, bool includeReason, string reason, string notice)
    {
        await using var lab = await CreateAsync();
        var id = await lab.Add().StartJobAsync("export", new Note("fails"), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = 1, state = 'failed', finished_at = now(), error_code = 'failed' WHERE id = $1", id);
        await lab.ExecuteAsync("""
            INSERT INTO portaqor.job_timeline (job_id, attempt, kind, detail)
            VALUES ($1, 1, 'failed', '{"failure":{"reason":"old_reason"}}')
            """, id);
        await lab.StartAsync(new JobInstanceOptions
        {
            Register = p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
                .FailureDisclosure(policy)
                .NotifyStarter(new JobNoticeOptions { IncludeReason = includeReason })
                .OnEnded((context, _, _) =>
                {
                    _seen.Enqueue(context.Reason ?? "-");
                    return Task.CompletedTask;
                })
                .Handle((_, _, _) => Task.FromResult(new Answer(""))),
        });
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal([notice], await NoticesAsync(lab));
        Assert.Equal([reason], _seen);
    }

    [Fact]
    public async Task A_retry_cannot_change_what_the_hook_or_the_notice_saw()
    {
        await using var lab = await CreateAsync();
        var instance = lab.Add();
        var id = await instance.StartJobAsync("export", new Note("fails"), Ada);
        // Both attempts have already ended when the worker picks up the first hook.
        foreach (var attempt in new[] { 1, 2 })
        {
            await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = $2, state = 'failed', finished_at = now(), error_code = 'failed' WHERE id = $1", id, attempt);
            await lab.ExecuteAsync("""
                INSERT INTO portaqor.job_timeline (job_id, attempt, kind, detail)
                VALUES ($1, $2, 'failed', jsonb_build_object('failure', jsonb_build_object('reason', 'failed_' || $2::int)))
                """, id, attempt);
            if (attempt == 2) break;
            var work = instance.Units.Begin();
            instance.Services.GetRequiredService<IJobControl>().Retry(work, id, "staff");
            await work.CommitAsync(JobLab.Token);
            await lab.ExecuteAsync("INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) VALUES ($1, 'reserve', 2, '42', 1)", id);
        }

        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded", "succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal(["fails: Failed failed failed_1 nothing True System", "fails: Failed failed failed_2 42 True System"], _seen.Order());
        Assert.Equal(["job.ended failed failed failed_1 export", "job.ended failed failed failed_2 export"], (await NoticesAsync(lab)).Order());
    }

    [Fact]
    public async Task A_lost_worker_lost_access_and_an_older_instance_are_ends_too()
    {
        await using var lab = await CreateAsync();
        var api = lab.Add();
        var (lost, denied, older) = (await api.StartJobAsync("export", new Note("lost"), Ada), await api.StartJobAsync("export", new Note("denied"), Ada), await api.StartJobAsync("export", new Note("older"), Ada));
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1", lost);
        // As 1.1.1 ends a job.
        await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now() WHERE id = $1", older);
        lab.Access.Inactive[Ada] = true;
        await lab.StartAsync();

        await Eventually.PassesAsync(() =>
        {
            Assert.Equal(
                ["denied: Denied denied - nothing True System", "lost: Failed worker_lost - nothing True System", "older: Succeeded - - nothing True System"], _seen.Order());
            return Task.CompletedTask;
        });
        Assert.Equal("denied", await lab.StateAsync(denied));
        Assert.Equal(["job.ended denied denied export", "job.ended failed worker_lost export", "job.ended succeeded export"], (await NoticesAsync(lab)).Order());
    }

    /// <summary>The job goes on in the other instance, so nothing may be undone.</summary>
    [Fact]
    public async Task A_shutdown_is_no_end_and_the_handler_can_tell()
    {
        await using var lab = await CreateAsync();
        var first = await lab.StartAsync();
        var id = await first.StartJobAsync("export", new Note("works"), Ada);
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);
        await first.StopAsync();

        Assert.Equal([JobStop.GoesOn], _stops);
        Assert.Equal("queued", await lab.StateAsync(id));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE ends IS NOT NULL"));
    }

    [Fact]
    public async Task End_work_and_notices_can_choose_different_outcomes_and_data()
    {
        JobEnd[] failures = [JobEnd.Failed];
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Message<JobEnded>("export.failed", LiveDelivery.OneActiveTab).KeptFor(TimeSpan.FromHours(1));
            p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
                .NotifyStarter(new JobNoticeOptions { MessageName = "export.failed", Outcomes = failures, IncludeCode = false, IncludeReason = false })
                .OnEnded([JobEnd.Succeeded], (_, input, _) =>
                {
                    _seen.Enqueue(input.Text);
                    return Task.CompletedTask;
                })
                .Handle((_, input, _) => input.Text == "fail"
                    ? throw new PermanentJobException("private") { Reason = "sensitive" }
                    : Task.FromResult(new Answer("ok")));
        });
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = await lab.StartAsync();
        failures[0] = JobEnd.Succeeded;
        foreach (var text in new[] { "fail", "success" })
        {
            var id = await instance.StartJobAsync("export", new Note(text), Ada);
            await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        }

        Assert.Equal(["success"], _seen);
        Assert.Equal(["export.failed failed export"], await NoticesAsync(lab));
    }

    [Fact]
    public async Task An_end_handler_can_have_a_shorter_time_limit_than_the_job()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .EndAttempts(1).EndLimits(TimeSpan.FromMilliseconds(250))
            .OnEnded((_, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token))
            .Handle((_, _, _) => Task.FromResult(new Answer(""))));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(["failed time_limit 1"], await lab.ListAsync("SELECT state, error_code, failures FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal("succeeded", await lab.StateAsync(id));
    }

    [Theory]
    [InlineData(1, "failed")]
    [InlineData(2, "queued")]
    public async Task The_first_claim_sets_the_hook_limit_even_if_the_worker_is_lost(int attempts, string afterLoss)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .EndAttempts(10).OnEnded((_, _, _) => throw new InvalidOperationException("Again.")).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var id = await lab.Add().StartJobAsync("export", new Note(""), Ada);
        await lab.ExecuteAsync("UPDATE portaqor.job SET attempt = 1, state = 'succeeded', finished_at = now() WHERE id = $1", id);
        await lab.ExecuteAsync("UPDATE portaqor.job SET released = true WHERE ends = $1", id);
        // Staff released this work while paused. A different deployment picks it up after the lease expires.
        string[] types = ["ended:export"];
        int[] versions = [1];
        var hook = await lab.ScalarAsync<Guid>(EngineSql.ClaimPaused, 1, Guid.NewGuid(), types, versions, versions, TimeSpan.FromSeconds(-1), $$"""{"ended:export":{{attempts}}}""");
        Assert.NotEqual(Guid.Empty, hook);
        await lab.ExecuteAsync(EngineSql.SweepLeases, true);
        Assert.Equal(afterLoss, await lab.StateAsync(hook));
        await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal("failed", await lab.StateAsync(hook)));
        Assert.Equal([$"failed {attempts} {attempts}"], await lab.ListAsync("SELECT state, failures, max_failures FROM portaqor.job WHERE id = $1", hook));
    }

    [Fact]
    public async Task The_job_and_its_hook_back_off_during_outages_and_honor_retry_after()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .Attempts(1).EndAttempts(1).OutageDelays(Backoff.From(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)), jitter: 0)
            .OnEnded((context, _, _) => context.Attempt == 1 ? throw new PortaqorException(ErrorCode.Unavailable, "Away.") : Task.CompletedTask)
            .Handle((context, _, _) => context.Attempt switch
            {
                <= 3 => throw new PortaqorException(ErrorCode.Unavailable, "Away."),
                4 => throw new PortaqorException(ErrorCode.Unavailable, "Wait.") { RetryAfter = TimeSpan.FromMinutes(5) },
                _ => Task.FromResult(new Answer("ok")),
            }));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);
        foreach (var (hook, attempt, seconds) in new[] { (false, 1, 60), (false, 2, 120), (false, 3, 120), (false, 4, 300), (true, 1, 60) })
        {
            await Eventually.PassesAsync(async () => Assert.Equal([$"queued {attempt} 0"], await lab.ListAsync(
                "SELECT state, deferrals, failures FROM portaqor.job WHERE (ends IS NOT NULL) = $1", hook)));
            Assert.InRange(await lab.ScalarAsync<int>("SELECT extract(epoch FROM run_after - now())::int FROM portaqor.job WHERE state = 'queued'"), seconds - 30, seconds);
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
        }

        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
    }

    [Fact]
    public async Task The_job_and_its_hook_have_independent_retry_delays()
    {
        var runs = 0;
        TimeSpan[] delays = [TimeSpan.FromMinutes(3)];
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .RetryDelays(delays, jitter: 0).EndAttempts(2).EndRetryDelays([TimeSpan.FromMinutes(4)], jitter: 0)
            .OnEnded((_, _, _) => ++runs < 2 ? throw new InvalidOperationException("Again.") : Task.CompletedTask)
            .Handle((context, _, _) => context.Attempt == 1 ? throw new InvalidOperationException("Again.") : Task.FromResult(new Answer(""))));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = await lab.StartAsync();
        delays[0] = TimeSpan.Zero;
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);
        await CheckDelayAsync(lab, 180, false);
        await CheckDelayAsync(lab, 240, true);
        Assert.Equal(2, await lab.ScalarAsync<int>("SELECT max_failures FROM portaqor.job WHERE ends = $1", id));
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal(2, runs);

        static async Task CheckDelayAsync(JobLab lab, int seconds, bool hook)
        {
            await Eventually.PassesAsync(async () => Assert.Equal(["queued 1"], await lab.ListAsync("SELECT state, failures FROM portaqor.job WHERE state = 'queued' AND failures > 0 AND (ends IS NOT NULL) = $1", hook)));
            Assert.InRange(await lab.ScalarAsync<int>("SELECT extract(epoch FROM run_after - now())::int FROM portaqor.job WHERE state = 'queued'"), seconds - 30, seconds);
            await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
        }
    }

    [Fact]
    public async Task A_slow_confirmation_can_give_the_worker_back_without_repeating_the_start()
    {
        var starts = 0;
        var confirms = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle(async (context, _, token) => await context.StartOnceAsync<Answer>("upload", (_, _) =>
            {
                starts++;
                throw new IOException("No response.");
            }, (_, _) => Task.FromResult<Answer?>(++confirms == 1 ? null : new Answer("ok")), Backoff.Every(TimeSpan.FromMinutes(3)), TimeSpan.FromHours(1), token)));
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);
        await Eventually.PassesAsync(async () => Assert.Equal(["queued 1"], await lab.ListAsync("SELECT state, attempt FROM portaqor.job WHERE id = $1", id)));
        Assert.InRange(await lab.ScalarAsync<int>("SELECT extract(epoch FROM run_after - now())::int FROM portaqor.job WHERE id = $1", id), 150, 180);
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now() WHERE id = $1", id);
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", await lab.StateAsync(id)));
        Assert.Equal((1, 2), (starts, confirms));
    }

    [Fact]
    public async Task A_hook_that_fails_runs_again_and_tells_the_starter_once()
    {
        var runs = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).NotifyStarter()
            .OnEnded((_, _, _) => ++runs < 2 ? throw new InvalidOperationException("Not now.") : Task.CompletedTask).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);

        await Eventually.PassesAsync(async () => Assert.Equal(["queued 1"], await lab.ListAsync("SELECT state, failures FROM portaqor.job WHERE ends = $1", id)));
        await lab.ExecuteAsync("UPDATE portaqor.job SET run_after = now()");
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        Assert.Equal(2, runs);
        Assert.Single(await NoticesAsync(lab));
        // The work after the end is no job of the contact.
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE contact_id = $1", Ada));
    }

    [Fact]
    public async Task Without_an_instance_that_knows_the_type_nothing_is_queued()
    {
        await using var lab = await JobLab.CreateAsync(postgres, Register);
        var api = lab.Add();
        var id = await api.StartJobAsync("export", new Note("x"), Ada);
        await api.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task The_data_of_the_job_stays_until_the_work_after_its_end_is_done()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.SignedIn()).DiscardData()
            .OnEnded((_, _, _) => Task.CompletedTask).Handle((_, _, _) => Task.FromResult(new Answer(""))));
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        var instance = lab.Add();
        var id = await instance.StartJobAsync("export", new Note("x"), Ada);
        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - interval '2 days' WHERE finished_at IS NOT NULL");
        var sweep = instance.Services.GetServices<IRetentionTask>().OfType<JobDataSweep>().Single();

        await sweep.RunBatchAsync(JobLab.Token);
        Assert.True(await lab.ScalarAsync<bool>("SELECT discarded_at IS NULL FROM portaqor.job WHERE id = $1", id));

        await instance.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(["succeeded"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE ends = $1", id)));
        await sweep.RunBatchAsync(JobLab.Token);
        Assert.True(await lab.ScalarAsync<bool>("SELECT discarded_at IS NOT NULL FROM portaqor.job WHERE id = $1", id));
    }
}
