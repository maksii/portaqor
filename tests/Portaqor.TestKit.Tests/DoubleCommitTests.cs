using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class DoubleCommitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_failed_operation_cannot_write_after_the_handler_has_ended()
    {
        ISharedState? state = null;
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("orders").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Approval>("draft", "orders", TimeSpan.FromMinutes(5));
            p.Operation<None, None>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((context, _, _) =>
            {
                state = context.State;
                throw new IOException("Failed.");
            });
        });

        await Assert.ThrowsAsync<IOException>(() => engine.CallAsync<None>("save", cancellationToken: Cancel));
        await Assert.ThrowsAsync<InvalidOperationException>(() => state!.SetAsync("draft", "all", "a", new Approval("late"), Cancel));
        Assert.Empty(engine.State<Approval>("draft", "all"));
    }

    [Theory]
    [InlineData(true, ErrorCode.Conflict)]
    [InlineData(false, ErrorCode.Limited)]
    public async Task A_refused_input_rolls_back_the_previous_job_changes_state_and_messages(bool cancelFirst, ErrorCode expected)
    {
        Guid jobId = default;
        await using var engine = new EngineDouble(p =>
        {
            p.Scope("orders").WithoutRecord("test").Allow(Rule.SignedIn());
            p.State<Approval>("draft", "orders", TimeSpan.FromMinutes(5));
            p.Job<None, None>("copy").WithoutRecord("test").Allow(Rule.SignedIn()).Input<Approval>("approval").StartableByPages()
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<None, None>("save").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, cancel) =>
            {
                var approval = new Approval("yes");
                await context.State.SetAsync("draft", "all", "a", approval, cancel);
                await context.Live.ChangedAsync("orders", "all", cancel);
                if (cancelFirst) await context.Jobs.CancelAsync(jobId, cancel);
                else await context.Jobs.SendInputAsync(jobId, "approval", approval, cancel);
                await context.Jobs.SendInputAsync(jobId, "approval", approval, cancel);
                return None.Value;
            });
        });

        var job = engine.StartJob("copy");
        jobId = job.Id;
        for (var i = 0; i < 99; i++) job.Answer("approval", new Approval("yes"));
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => engine.CallAsync<None>("save", cancellationToken: Cancel));
        Assert.Equal(expected, refused.Code);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Empty(engine.State<Approval>("draft", "all"));
        Assert.Empty(engine.Messages);
        // The last place is still available.
        job.Answer("approval", new Approval("yes"));
    }
}
