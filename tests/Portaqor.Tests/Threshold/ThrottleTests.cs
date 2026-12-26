using Microsoft.Extensions.Time.Testing;
using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

public sealed class ThrottleTests
{
    /// <summary>A contact changes something in a loop. The first change counts at once, and the last one is never lost.</summary>
    [Fact]
    public void What_comes_within_a_second_is_done_together_at_its_end()
    {
        var time = new FakeTimeProvider();
        using var throttle = new Throttle(time);
        var done = new List<int>();
        for (var i = 1; i <= 100; i++)
        {
            var number = i;
            throttle.Run("path", () => done.Add(number));
        }

        throttle.Run("other", () => done.Add(-1));
        Assert.Equal([1, -1], done);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1, -1, 100], done);
        // The pause begins again after the second time.
        throttle.Run("path", () => done.Add(101));
        Assert.Equal(3, done.Count);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(101, done[^1]);
        time.Advance(TimeSpan.FromSeconds(1));
        throttle.Run("path", () => done.Add(102));
        Assert.Equal(102, done[^1]);
    }
}
