using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>
/// A job's audit entries when the answer of the commit that stores one is lost: each is there once. In every test PostgreSQL has committed, and only the
/// answer does not arrive.
/// </summary>
public sealed class LostAuditTests(PostgresFixture postgres)
{
    private const string Entries = "SELECT operation || ' ' || coalesce(outcome, '?') FROM portaqor.audit_entry WHERE job_id = $1 ORDER BY id";

    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>The worker hears of nothing: no hint arrives, and the renewal of the lease, which also tells of a cancel, is far away.</summary>
    private static JobInstanceOptions Unaware(int port) => new()
    {
        Port = port,
        Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(5), RenewEvery = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromMinutes(4) },
    };

    private static CutConnection Proxy(JobLab lab) => new(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port);

    private static Func<string, bool> Holds(string text) => request => request.Contains(text, StringComparison.Ordinal);

    private static async Task HasEntriesAsync(JobLab lab, CutConnection cut, Guid job, params string[] expected)
    {
        await Eventually.PassesAsync(async () => Assert.Equal(expected, await lab.ListAsync(Entries, job)));
        Assert.True(cut.HasCutAnswer);
    }

    [Fact]
    public async Task A_time_limit_while_a_committed_wait_is_being_acknowledged_preserves_its_audit()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .Input<Note>("approval").RequireAudit().TimeLimit(TimeSpan.FromSeconds(1))
            .Handle(async (c, _, token) =>
            {
                using var registration = token.Register(() => stopped.TrySetResult());
                return new Answer((await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(1), token)).Value.Text);
            }));
        var api = lab.Add();
        var job = await api.StartJobAsync("order", new Note("chairs"), Ada);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var proxy = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer =>
            {
                if (answer.IndexOf("waiting"u8) >= 0 && blocked.TrySetResult()) release.Wait(JobLab.Token);
            },
        };
        var options = Unaware(proxy.Port);
        var worker = await lab.StartAsync(options with { Times = options.Times with { PollEvery = TimeSpan.FromMinutes(1) } });
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
            Assert.Equal("waiting", await lab.StateAsync(job));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
            await Task.Delay(JobLab.Short.Grace * 2, JobLab.Token);
        }
        finally
        {
            release.Set();
        }

        await worker.StopAsync();
        Assert.Equal(["job order waiting"], await lab.ListAsync(Entries, job));
    }

    [Fact]
    public async Task A_cancellation_after_a_wait_does_not_change_the_waiting_attempts_audit_when_its_answer_is_lost()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .Input<Note>("approval").RequireAudit()
            .Handle(async (c, _, token) => new Answer((await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(1), token)).Value.Text)));
        var api = lab.Add();
        await using var cut = Proxy(lab);
        var worker = await lab.StartAsync(Unaware(cut.Port));
        cut.CutAnswerTo(request =>
        {
            if (!request.Contains("UPDATE portaqor.job_input", StringComparison.Ordinal)) return false;
            // This request will still reach PostgreSQL. No verification can reach it until the page cancels.
            cut.IsDown = true;
            return true;
        });
        var job = await api.StartJobAsync("order", new Note("chairs"), Ada);
        try
        {
            await lab.WaitForAsync(job, "waiting", TimeSpan.FromSeconds(5));
            await api.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        }
        finally
        {
            cut.IsDown = false;
        }

        await HasEntriesAsync(lab, cut, job, "job order waiting", "job order cancelled");
        await worker.StopAsync();
        Assert.Equal(["started", "waiting", "cancelled"], await lab.TimelineAsync(job));
    }

    [Fact]
    public async Task A_job_that_code_cancels_at_once_keeps_the_entry_of_its_end()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
            .Handle(async (c, _, cancellationToken) => new Answer((await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(10), cancellationToken)).Value.Text)));
        await using var cut = Proxy(lab);
        var instance = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");

        cut.CutAnswerTo(Holds("cancel_requested_by"));
        await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);

        await HasEntriesAsync(lab, cut, job, "job order cancelled");
        Assert.Equal("cancelled", await lab.StateAsync(job));
    }

    /// <summary>The attempt gives the job back, because another system is away, and a cancel has arrived meanwhile: the job ends here.</summary>
    [Fact]
    public async Task A_cancelled_job_that_is_given_back_keeps_the_entry_of_its_end()
    {
        var inside = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        CutConnection? proxy = null;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn())
            .Handle(async (_, _, _) =>
            {
                inside.TrySetResult();
                await go.Task;
                proxy!.CutAnswerTo(Holds("'given_back'"));
                throw new PortaqorException(ErrorCode.Unavailable, "The other system is away.");
            }));
        lab.Signals.IsBroken = true;
        await using var cut = proxy = Proxy(lab);
        var instance = await lab.StartAsync(Unaware(cut.Port));
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        go.SetResult();

        await HasEntriesAsync(lab, cut, job, "job order cancelled");
        Assert.Equal(["started", "cancel_requested", "cancelled"], await lab.TimelineAsync(job));
    }

    [Theory]
    [InlineData("succeeds", "succeeded")]
    [InlineData("fails", "failed")]
    [InlineData("waits and is cancelled", "cancelled")]
    public async Task The_end_of_an_attempt_has_one_entry(string how, string outcome)
    {
        var inside = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        CutConnection? proxy = null;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
            .Handle(async (c, _, cancellationToken) =>
            {
                inside.TrySetResult();
                await go.Task;
                proxy!.CutAnswerTo(CutConnection.StoresAudit);
                if (how == "fails") throw new PermanentJobException("No.");
                if (how != "succeeds") await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(10), cancellationToken);
                return new Answer("done");
            }));
        lab.Signals.IsBroken = true;
        await using var cut = proxy = Proxy(lab);
        var instance = await lab.StartAsync(Unaware(cut.Port));
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        if (how == "waits and is cancelled") await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        go.SetResult();

        await HasEntriesAsync(lab, cut, job, $"job order {outcome}");
        Assert.Equal(outcome, await lab.StateAsync(job));
    }

    [Fact]
    public async Task The_entry_before_the_work_and_its_outcome_are_each_stored_once()
    {
        var runs = 0;
        CutConnection? proxy = null;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).RequireAudit()
            .Handle((_, _, _) =>
            {
                Interlocked.Increment(ref runs);
                Assert.True(proxy!.HasCutAnswer);
                proxy.CutAnswerTo(CutConnection.StoresAudit);
                return Task.FromResult(new Answer("done"));
            }));
        await using var cut = proxy = Proxy(lab);
        var instance = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        cut.CutAnswerTo(CutConnection.StoresAudit);
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);

        await lab.WaitForAsync(job, "succeeded");
        await HasEntriesAsync(lab, cut, job, "job order succeeded");
        Assert.Equal(1, runs);
    }

    /// <summary>The sweep is one statement of its own. It finds the job already late when it runs first.</summary>
    [Theory]
    [InlineData("input_deadline", "failed", "state = 'waiting', attempt = 1, wait_name = 'approval', wait_deadline = clock_timestamp() - interval '1 minute'")]
    [InlineData("worker_lost", "cancelled",
        "state = 'running', attempt = 1, worker_id = gen_random_uuid(), lease_until = clock_timestamp() - interval '1 minute', cancel_requested_at = clock_timestamp()")]
    public async Task A_job_that_the_sweep_ends_has_one_entry(string sweep, string end, string left)
    {
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
            .Handle((_, _, _) => Task.FromResult(new Answer("done"))));
        await using var cut = Proxy(lab);
        var instance = lab.Add(new JobInstanceOptions { Port = cut.Port });
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        // As a job is left that waits too long, or whose worker died while a cancel was on the way.
        await lab.ExecuteAsync($"UPDATE portaqor.job SET {left} WHERE id = $1", job);

        cut.CutAnswerTo(Holds(sweep));
        await instance.StartAsync();

        await lab.WaitForAsync(job, end);
        await HasEntriesAsync(lab, cut, job, $"job order {end}");
    }
}
