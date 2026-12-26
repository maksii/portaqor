using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

public sealed class RefreshPlanTests
{
    private static readonly TimeSpan Round = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(0)]
    [InlineData(0, 10, 20, 30)]
    [InlineData(1, 1)]
    [InlineData(1, 1, 3, 5, 7)]
    [InlineData(1, 2, 3, 5, 7)]
    [InlineData(2, 1, 1, 3, 3)]
    [InlineData(0, 5, 5, 6)]
    [InlineData(1, -5, 30, 30, 30)]
    [InlineData(3, 0, 0, 0)]
    [InlineData(10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)]
    public void As_few_batches_are_sent_as_are_needed_to_be_in_time(int expected, params int[] left) =>
        Assert.Equal(expected, FactRefresher.BatchesNow([.. left.Select(seconds => TimeSpan.FromSeconds(seconds))], Round));

    /// <summary>Six batches of contacts whose pages opened at the same moment: never more than one in a round.</summary>
    [Fact]
    public void Batches_spread_over_the_rounds_by_themselves()
    {
        var age = TimeSpan.FromSeconds(25);
        var left = Enumerable.Repeat(age, 6).ToList();
        for (var round = 0; round < 150; round++)
        {
            left.Sort();
            var now = FactRefresher.BatchesNow(left, Round);
            Assert.InRange(now, 0, 1);
            for (var i = 0; i < left.Count; i++) left[i] = i < now ? age : left[i];
            Assert.All(left, time => Assert.True(time >= TimeSpan.Zero));
            left = [.. left.Select(time => time - Round)];
        }
    }

    /// <summary>
    /// 5,000 contacts with open pages are 25 batches, which began all together. A fact of 30 seconds is used until it is 28 seconds old, so a
    /// batch can wait 14 rounds: 25 requests in 14 rounds are enough, and no five rounds need more than 9. Two instances may send 20 requests
    /// in ten seconds. A batch sent before it must be is sent again sooner, and batches left bunched put 10 into some five rounds.
    /// </summary>
    [Fact]
    public void Batches_are_refreshed_no_more_often_than_needed_and_spread_evenly()
    {
        const int Cycle = 14;
        var fresh = TimeSpan.FromSeconds(28.1);
        var left = Enumerable.Repeat(fresh, 25).ToList();
        var owed = 0.0;
        var sent = new List<int>();
        for (var round = 0; round < Cycle * 40; round++)
        {
            left.Sort();
            var now = FactRefresher.BatchesSpread(left, Round, ref owed);
            for (var i = 0; i < left.Count; i++) left[i] = i < now ? fresh : left[i];
            Assert.All(left, time => Assert.True(time >= TimeSpan.Zero));
            left = [.. left.Select(time => time - Round)];
            sent.Add(now);
        }

        // The first cycles spread what began together.
        var steady = sent.Skip(Cycle * 10).ToList();
        Assert.InRange(steady.Sum(), 25 * 30, (25 * 30) + 5);
        Assert.InRange(Enumerable.Range(0, steady.Count - 4).Max(from => steady.Skip(from).Take(5).Sum()), 1, 9);
    }
}
