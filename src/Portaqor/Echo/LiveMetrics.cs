using System.Diagnostics;
using System.Diagnostics.Metrics;
using Portaqor.Configuration;
using Portaqor.Scry;

namespace Portaqor.Echo;

/// <summary>Numbers about live updates. The host decides where they go.</summary>
internal static class LiveMetrics
{
    public static UpDownCounter<long> Streams { get; } = Telemetry.Meter.CreateUpDownCounter<long>("portaqor.live.streams", "{stream}", "Open streams.");

    public static Counter<long> SlowReaders { get; } =
        Telemetry.Meter.CreateCounter<long>("portaqor.live.slow_readers", "{stream}", "Streams that were disconnected because the page did not read.");

    public static Counter<long> Refused { get; } =
        Telemetry.Meter.CreateCounter<long>("portaqor.live.refused", "{topic}", "Jobs and scopes that a page asked to follow and may not.");

    public static Histogram<double> Delay { get; } =
        Telemetry.Meter.CreateHistogram("portaqor.live.delay", "s", "Time from the change to the moment in which this instance sends the event to its pages.", advice: Telemetry.Seconds);

    public static TagList TagsOf(SiteRuntime site) => new() { { "environment", site.Environment.Name }, { "site", site.Name } };
}
