namespace Portaqor.Tests;

public sealed class BackoffTests
{
    [Fact]
    public void Each_pause_is_twice_as_long_until_the_longest_one()
    {
        var pauses = Backoff.From(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var (at, given) = (TimeSpan.Zero, new List<double>());
        for (var i = 0; i < 5; i++)
        {
            var pause = pauses.After(at);
            given.Add(pause.TotalSeconds);
            at += pause;
        }

        Assert.Equal([1, 2, 4, 5, 5], given);
        Assert.Equal(TimeSpan.FromSeconds(2), Backoff.Every(TimeSpan.FromSeconds(2)).After(TimeSpan.FromHours(1)));
    }

    /// <summary>A timer drops a part of a millisecond, so without rounding up the questions followed each other hundreds of times just before the deadline.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(9_999, 1)]
    [InlineData(10_001, 2)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    public void The_last_pause_is_never_shorter_than_the_timer_can_wait(long leftTicks, int milliseconds) =>
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), Backoff.Every(TimeSpan.FromSeconds(1)).After(TimeSpan.Zero, TimeSpan.FromTicks(leftTicks)));

    [Fact]
    public void A_pause_that_is_too_short_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.Every(TimeSpan.FromMilliseconds(99)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.From(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
    }
}
