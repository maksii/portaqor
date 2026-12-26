using Microsoft.Extensions.Time.Testing;
using Portaqor.Traverse;

namespace Portaqor.Tests.Traverse;

public sealed class EnginePartsTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void The_age_of_the_connection_starts_again_after_every_failure()
    {
        var age = new ConnectionAge(_time);
        Assert.Equal(TimeSpan.Zero, age.Value);
        Answer(5);
        Assert.Equal(TimeSpan.FromSeconds(40), age.Value);
        // Only the first failure in a row is news.
        Assert.True(age.Failed());
        Assert.False(age.Failed());
        Assert.Equal(TimeSpan.Zero, age.Value);
        Answer(2);
        Assert.Equal(TimeSpan.FromSeconds(10), age.Value);
        // A process that stood still has not seen what happened meanwhile.
        _time.Advance(TimeSpan.FromSeconds(16));
        Assert.Equal(TimeSpan.Zero, age.Value);
        Answer(2);
        Assert.Equal(TimeSpan.FromSeconds(10), age.Value);
        Assert.True(age.Failed());

        void Answer(int times)
        {
            for (var number = 0; number < times; number++)
            {
                if (number > 0) _time.Advance(TimeSpan.FromSeconds(10));
                age.Answered();
            }
        }
    }

    [Fact]
    public async Task A_bell_that_rang_before_the_wait_is_heard()
    {
        var bell = new Bell(_time);
        bell.Ring();
        bell.Ring();
        await bell.WaitAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        // Both rings were one.
        var second = bell.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var third = bell.WaitAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken);
        bell.Ring();
        await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void The_times_of_the_engine_fit_together()
    {
        var times = new EngineTimes();
        // A handler has stopped, with its grace, before the lease ends in the database. Two renewals can fail before that.
        Assert.True(times.StopAfter + times.Grace < times.Lease);
        Assert.True(2 * times.RenewEvery + times.QueryLimit <= times.StopAfter);
        // A removed role ends a job within a minute.
        Assert.True(times.AccessAge + times.CheckAccessEvery < TimeSpan.FromSeconds(60));
        // The host waits 30 seconds.
        Assert.True(times.ShutdownLimit + times.Grace <= TimeSpan.FromSeconds(30));
        // After a lost instance its jobs continue within 90 seconds: lease, sweep and the first pause with its random part.
        Assert.True(times.Lease + times.SweepEvery + 1.2 * TimeSpan.FromSeconds(10) + times.PollEvery < TimeSpan.FromSeconds(90));
    }
}
