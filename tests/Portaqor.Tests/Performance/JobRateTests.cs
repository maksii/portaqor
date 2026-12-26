using Portaqor.Performance;

namespace Portaqor.Tests.Performance;

/// <summary>The judgement of the hour of job rate, which no short run reaches.</summary>
public sealed class JobRateTests
{
    private static IEnumerable<(double, double)> Hour(Func<double, double> megabytes) =>
        Enumerable.Range(1, 60).Select(minute => (minute * 60.0, megabytes(minute)));

    [Fact]
    public void A_database_that_stops_growing_after_half_an_hour_has_no_growth() =>
        Assert.Equal(0, JobScenarios.GrowthAfterHalfAnHour(Hour(minute => Math.Min(minute, 12) * 10)));

    [Fact]
    public void A_database_that_goes_on_growing_is_seen() =>
        Assert.Equal(100, JobScenarios.GrowthAfterHalfAnHour(Hour(minute => minute * 10)));
}
