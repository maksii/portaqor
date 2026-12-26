using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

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
        if (loseAnswer) Assert.True(cut.HasCut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_cancel_that_was_accepted_ends_a_job_that_then_waits_for_input(bool loseAnswer) => RunCancelledAsync(throws: false, loseAnswer);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_cancel_that_was_accepted_ends_a_job_whose_attempt_then_fails(bool loseAnswer) => RunCancelledAsync(throws: true, loseAnswer);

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

        Assert.True(cut.HasCut);
        Assert.Equal(1, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_input WHERE job_id = $1", order));
        // The second wait still has nothing to take.
        await lab.WaitForAsync(order, "waiting");
    }
}
