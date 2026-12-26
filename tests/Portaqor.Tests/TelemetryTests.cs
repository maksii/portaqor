using System.Diagnostics.Metrics;
using System.Reflection;
using Portaqor.Calls;

namespace Portaqor.Tests;

public sealed class TelemetryTests
{
    /// <summary>The usual steps of OpenTelemetry are for milliseconds: 5, 10, 25 and so on. With seconds almost everything would be in the first one.</summary>
    [Fact]
    public void Every_duration_has_steps_for_seconds()
    {
        var durations = typeof(CallState).Assembly.GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(field => field.FieldType == typeof(Histogram<double>)).Select(field => (Histogram<double>)field.GetValue(null)!).ToList();

        Assert.True(durations.Count >= 4);
        Assert.All(durations, duration => Assert.Equal((duration.Name, "s", true), (duration.Name, duration.Unit, duration.Advice?.HistogramBucketBoundaries is [< 0.1, ..])));
    }
}
