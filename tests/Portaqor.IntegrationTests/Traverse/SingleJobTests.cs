using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task An_instance_of_the_version_before_can_still_store_jobs()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => Export(p, Task.CompletedTask));
        // It knows nothing of the key, so its jobs are not limited.
        for (var number = 0; number < 2; number++)
        {
            await lab.ExecuteAsync(
                "INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, reference, input) VALUES ($1, 'main', 'customers', 'export', 1, 'contact', $2, 'x', '{\"text\":\"A100\"}')",
                Guid.CreateVersion7(), Ada);
        }

        await lab.StartAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'")));
    }
}
