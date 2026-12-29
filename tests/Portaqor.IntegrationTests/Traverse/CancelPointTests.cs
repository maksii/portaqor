using Microsoft.Extensions.DependencyInjection;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>After <see cref="JobContext.DisallowCancelAsync"/> a job goes on to its own end, whoever wants to cancel it.</summary>
public sealed class CancelPointTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _attempts;

    /// <summary>The first attempt stops where the text says. A later one ends.</summary>
    private async Task<Answer> SendAsync(JobContext context, Note input, CancellationToken stop)
    {
        var attempt = Interlocked.Increment(ref _attempts);
        await context.StepAsync("send", async (_, token) =>
        {
            await context.DisallowCancelAsync(token);
            return true;
        }, stop);
        await context.DisallowCancelAsync(stop);
        _closed.TrySetResult();
        if (attempt == 1)
        {
            if (input.Text is "fails") throw new PortaqorException(ErrorCode.Failed, "The other system says no.") { RetryAfter = TimeSpan.FromMilliseconds(100) };
            if (input.Text is "works") await _go.Task.WaitAsync(stop);
        }

        if (input.Text is "waits") await context.WaitForAsync<Note>("approval", TimeSpan.FromHours(1), stop);
        return new Answer("sent");
    }

    private Task<JobLab> CreateAsync() => JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn())
        .Input<Note>("approval").Handle(SendAsync));

    private static async Task RefusedAsync(JobInstance instance, Guid id)
    {
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token));
        Assert.Equal((ErrorCode.Conflict, "too_late"), (refusal.Code, refusal.Reason));
        // Staff, who ask no rule.
        var work = instance.Units.Begin();
        instance.Services.GetRequiredService<IJobControl>().Cancel(work, id, "staff:x");
        refusal = await Assert.ThrowsAsync<PortaqorException>(() => work.CommitAsync(JobLab.Token));
        Assert.Equal((ErrorCode.Conflict, "too_late"), (refusal.Code, refusal.Reason));
    }

    [Theory]
    [InlineData("works")]
    [InlineData("waits")]
    [InlineData("fails")]
    public async Task Nobody_can_cancel_it_any_more(string text)
    {
        await using var lab = await CreateAsync();
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("order", new Note(text), Ada);
        await _closed.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);
        if (text is "waits") await lab.WaitForAsync(id, "waiting");
        if (text is not "fails") await RefusedAsync(instance, id);

        _go.TrySetResult();
        if (text is "waits") await instance.Call(Ada).Jobs.SendInputAsync(id, "approval", new Note("yes"), JobLab.Token);
        await lab.WaitForAsync(id, "succeeded");
        Assert.Equal(1, (await lab.TimelineAsync(id)).Count(kind => kind is "cancel_closed"));
        Assert.DoesNotContain("cancel_requested", await lab.TimelineAsync(id));
        // A job that has ended is what the page wanted, as before.
        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shutdown_or_a_lost_worker_does_not_open_it_again(bool isLost)
    {
        await using var lab = await CreateAsync();
        var first = await lab.StartAsync();
        var id = await first.StartJobAsync("order", new Note("works"), Ada);
        await _closed.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);
        await first.StopAsync();
        Assert.Equal("queued", await lab.StateAsync(id));
        if (isLost) await lab.ExecuteAsync("UPDATE portaqor.job SET state = 'running', worker_id = gen_random_uuid(), lease_until = now() - interval '1 second' WHERE id = $1", id);
        await RefusedAsync(lab.Add(), id);

        await lab.StartAsync();
        await lab.WaitForAsync(id, "succeeded");
        Assert.Contains("sent", await lab.ScalarAsync<string>("SELECT result::text FROM portaqor.job WHERE id = $1", id), StringComparison.Ordinal);
    }

    /// <summary>The worker does not know of the cancellation, because no hint arrives.</summary>
    [Fact]
    public async Task A_cancellation_that_was_faster_ends_the_job_before_the_work()
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasSent = false;
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<Note, Answer>("order").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, stop) =>
        {
            inside.TrySetResult();
            await _go.Task;
            await context.DisallowCancelAsync(stop);
            hasSent = true;
            return new Answer("sent");
        }));
        lab.Signals.IsBroken = true;
        var instance = await lab.StartAsync(new JobInstanceOptions
        {
            Times = JobLab.Short with { Lease = TimeSpan.FromMinutes(5), RenewEvery = TimeSpan.FromMinutes(1), StopAfter = TimeSpan.FromMinutes(4) },
        });
        var id = await instance.StartJobAsync("order", new Note("x"), Ada);
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        await instance.Call(Ada).Jobs.CancelAsync(id, JobLab.Token);
        _go.SetResult();

        await lab.WaitForAsync(id, "cancelled");
        Assert.False(hasSent);
        Assert.Equal(["started", "cancel_requested", "cancelled"], await lab.TimelineAsync(id));
    }

    /// <summary>As the version before cancels a job: it knows nothing of the new column.</summary>
    [Fact]
    public async Task An_older_instance_cannot_cancel_it_either()
    {
        await using var lab = await CreateAsync();
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("order", new Note("works"), Ada);
        await _closed.Task.WaitAsync(TimeSpan.FromSeconds(10), JobLab.Token);

        var refusal = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => lab.ExecuteAsync("UPDATE portaqor.job SET cancel_requested_at = now() WHERE id = $1", id));

        Assert.Equal(DatabaseErrors.WrongState, refusal.SqlState);
    }

    [Fact]
    public async Task Only_an_erasure_that_has_waited_ends_it()
    {
        await using var lab = await CreateAsync();
        var instance = await lab.StartAsync();
        var id = await instance.StartJobAsync("order", new Note("waits"), Ada);
        await lab.WaitForAsync(id, "waiting");
        var work = instance.Units.Begin();
        instance.Services.GetRequiredService<IJobControl>().Cancel(work, id, "erase", evenIfTooLate: true);
        await work.CommitAsync(JobLab.Token);

        Assert.Equal("cancelled", await lab.StateAsync(id));
    }
}
