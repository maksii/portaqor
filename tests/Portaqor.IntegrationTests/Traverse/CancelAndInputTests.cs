using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>An accepted cancel is never lost, and one input stays one input, also when the answer of a commit is lost.</summary>
public sealed class CancelAndInputTests(PostgresFixture postgres)
{
    private const string Audit = "SELECT outcome FROM portaqor.audit_entry WHERE job_id = $1";

    private static readonly Guid Ada = Guid.NewGuid();

    /// <summary>The worker hears of nothing: no hint arrives, and the renewal of the lease, which also tells of a cancel, is far away.</summary>
    private static JobInstanceOptions Unaware(int? port = null) => new()
    {
        Port = port,
        Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(5), RenewEvery = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromMinutes(4) },
    };

    /// <summary>Cuts the connection when an answer with this text arrives, so after PostgreSQL has committed.</summary>
    private sealed class Cutter : IAsyncDisposable
    {
        private readonly CutConnection _connection;
        private volatile byte[]? _marker;

        public Cutter(JobLab lab)
        {
            _connection = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
            {
                ChangeAnswers = answer =>
                {
                    if (_marker is not { } marker || answer.IndexOf(marker) < 0) return;
                    _marker = null;
                    _connection!.CutAnswers(1);
                },
            };
        }

        public int Port => _connection.Port;

        public bool HasCut => _marker is null;

        public void CutAt(string marker) => _marker = System.Text.Encoding.ASCII.GetBytes(marker);

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    /// <summary>A job that runs until the test lets it go on, cancelled in between.</summary>
    private async Task RunCancelledAsync(bool throws, bool loseAnswer)
    {
        var inside = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        Cutter? cut = null;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
            .Handle(async (c, _, cancellationToken) =>
            {
                inside.TrySetResult();
                await go.Task;
                if (loseAnswer) cut!.CutAt("cancelled");
                if (throws) throw new InvalidOperationException("The other system says no.");
                var approval = await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(10), cancellationToken);
                return new Answer(approval.Value.Text);
            }));
        lab.Signals.IsBroken = true;
        await using var cutting = cut = new Cutter(lab);
        var instance = await lab.StartAsync(Unaware(cut.Port));
        var job = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        await instance.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        go.SetResult();

        await Eventually.PassesAsync(async () => Assert.Equal(["cancelled"], await lab.ListAsync(Audit, job)));
        Assert.Equal("cancelled", await lab.StateAsync(job));
        Assert.Equal(["started", "cancel_requested", "cancelled"], await lab.TimelineAsync(job));
        Assert.Equal(["cancelled - -"], await lab.ListAsync("SELECT state, wait_name, wait_deadline FROM portaqor.job WHERE id = $1 AND finished_at IS NOT NULL", job));
        if (loseAnswer) await Eventually.TrueAsync(() => cut.HasCut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_cancel_that_was_accepted_ends_a_job_that_then_waits_for_input(bool loseAnswer) => RunCancelledAsync(throws: false, loseAnswer);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_cancel_that_was_accepted_ends_a_job_whose_attempt_then_fails(bool loseAnswer) => RunCancelledAsync(throws: true, loseAnswer);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_cancel_hint_that_overtakes_the_claim_answer_is_checked_before_the_handler_runs(bool cancelled, bool overflow)
    {
        var calls = 0;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new Answer("done"));
            }));
        lab.Signals.DeliverInline = true;
        var api = lab.Add();
        var job = await api.StartJobAsync("order", new Note("claim-marker"), Ada);
        // Hold the answer containing the input. The API uses a different connection and sees the claim already committed.
        using var release = new ManualResetEventSlim();
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = new CutConnection(new NpgsqlConnectionStringBuilder(lab.ConnectionString).Port)
        {
            ChangeAnswers = answer =>
            {
                if (answer.IndexOf("claim-marker"u8) >= 0 && claimed.TrySetResult()) release.Wait(JobLab.Token);
            },
        };
        try
        {
            await lab.StartAsync(Unaware(proxy.Port));
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);
            Assert.Equal("running", await lab.StateAsync(job));
            if (overflow)
            {
                // Many cancellations on other instances while this answer is stalled. The last hint is lost.
                for (var i = 0; i < 2048; i++) lab.Signals.Ring(Hints.Cancel + Guid.CreateVersion7().ToString("D"));
                lab.Signals.IsBroken = true;
            }

            if (cancelled) await api.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
            else lab.Signals.Ring(Hints.Cancel + job.ToString("D")); // A delayed hint, with no current cancellation.
            Assert.Contains(Hints.Cancel + job.ToString("D"), lab.Signals.Hints);
        }
        finally
        {
            release.Set();
        }

        await lab.WaitForAsync(job, cancelled ? "cancelled" : "succeeded", TimeSpan.FromSeconds(5));
        Assert.Equal(cancelled ? 0 : 1, Volatile.Read(ref calls));
        Assert.Equal(cancelled ? ["started", "cancel_requested", "cancelled"] : ["started", "succeeded"], await lab.TimelineAsync(job));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_running_staff_retry_ignores_an_old_cancel_hint_but_honours_a_new_request(bool cancelRetry)
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Attempts(1).Handle(async (context, _, token) =>
            {
                if (context.Attempt == 1)
                {
                    first.SetResult();
                    await fail.Task.WaitAsync(token);
                    throw new InvalidOperationException("Order submission failed.");
                }

                retry.SetResult();
                await finish.Task.WaitAsync(token);
                return new Answer("done");
            }));
        lab.Signals.DeliverInline = true;
        var worker = await lab.StartAsync(Unaware());
        var job = await worker.StartJobAsync("order", new Note("chairs"), Ada);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
        // Wait for the first renewal so that no further renewal tells this attempt about the cancellation.
        await Eventually.TrueAsync(() => lab.ScalarAsync<bool>("SELECT lease_until > started_at + interval '5 minutes' FROM portaqor.job WHERE id = $1", job));
        lab.Signals.IsBroken = true;
        await worker.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        var delayed = Assert.Single(lab.Signals.Hints, hint => hint.StartsWith(Hints.Cancel, StringComparison.Ordinal));
        fail.SetResult();
        await lab.WaitForAsync(job, "failed");
        lab.Signals.IsBroken = false;
        var work = worker.Units.Begin();
        worker.Services.GetRequiredService<IJobControl>().Retry(work, job, "staff:1");
        await work.CommitAsync(JobLab.Token);
        await retry.Task.WaitAsync(TimeSpan.FromSeconds(5), JobLab.Token);
        var lease = await lab.ScalarAsync<DateTime>("SELECT lease_until FROM portaqor.job WHERE id = $1", job);
        lab.Signals.Ring(delayed);
        // The worker must check the hint before we let the retry finish or request a new cancellation.
        await Eventually.TrueAsync(() => lab.ScalarAsync<bool>("SELECT finished_at IS NOT NULL OR lease_until > $2 FROM portaqor.job WHERE id = $1", job, lease));
        Assert.Equal("running", await lab.StateAsync(job));
        if (cancelRetry) await worker.Call(Ada).Jobs.CancelAsync(job, JobLab.Token);
        else finish.SetResult();
        await Eventually.TrueAsync(() => lab.ScalarAsync<bool>("SELECT finished_at IS NOT NULL FROM portaqor.job WHERE id = $1", job), TimeSpan.FromSeconds(5));
        Assert.Equal(cancelRetry ? "cancelled" : "succeeded", await lab.StateAsync(job));
    }

    [Fact]
    public async Task A_late_approval_cannot_revive_a_job_before_the_worker_checks_deadlines()
    {
        await using var lab = await JobLab.CreateAsync(postgres, p =>
            p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
                .Handle(async (c, _, stop) => new Answer((await c.WaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop)).Value.Text)));
        var worker = await lab.StartAsync();
        var job = await worker.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(job, "waiting");
        await worker.StopAsync();

        // The API is still available during the worker outage.
        var api = lab.Add();
        await lab.ExecuteAsync("UPDATE portaqor.job SET wait_deadline = now() - interval '1 minute' WHERE id = $1", job);
        var error = await Assert.ThrowsAsync<PortaqorException>(() => api.Call(Ada).Jobs.SendInputAsync(job, "approval", new Note("yes"), JobLab.Token));
        Assert.Equal(ErrorCode.Conflict, error.Code);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", job));

        await api.StartAsync();
        await lab.WaitForAsync(job, "failed");
        Assert.Equal("input_deadline", await lab.ScalarAsync<string>("SELECT error_code FROM portaqor.job WHERE id = $1", job));
        Assert.Equal(["started", "waiting", "failed"], await lab.TimelineAsync(job));
        Assert.Equal(["failed"], await lab.ListAsync(Audit, job));
    }

    [Fact]
    public async Task One_input_of_a_handler_stays_one_input_when_the_answer_of_the_commit_is_lost()
    {
        Cutter? cut = null;
        await using var lab = await JobLab.CreateAsync(postgres, p =>
        {
            p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Note>("approval")
                .Handle(async (c, _, cancellationToken) =>
                {
                    var first = await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(10), cancellationToken);
                    var second = await c.WaitForAsync<Note>("approval", TimeSpan.FromMinutes(10), cancellationToken);
                    return new Answer($"{first.Value.Text}, {second.Value.Text}");
                });
            p.Job<RowInput, Answer>("approve").WithoutRecord("test").Allow(Rule.SignedIn())
                .Handle(async (c, input, cancellationToken) =>
                {
                    cut!.CutAt("INSERT 0 ");
                    await c.Jobs.SendInputAsync(input.Id, "approval", new Note("yes"), cancellationToken);
                    return new Answer("sent once");
                });
        });
        await using var cutting = cut = new Cutter(lab);
        var instance = await lab.StartAsync(new JobInstanceOptions { Port = cut.Port });
        var order = await instance.StartJobAsync("order", new Note("chairs"), Ada);
        await lab.WaitForAsync(order, "waiting");
        var sender = await instance.StartJobAsync("approve", new RowInput(order), Ada);
        await lab.WaitForAsync(sender, "succeeded");

        await Eventually.TrueAsync(() => cut.HasCut);
        Assert.Equal(1, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", order));
        // The second wait still has nothing to take.
        await lab.WaitForAsync(order, "waiting");
    }
}
