using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;

namespace Portaqor.TestKit;

/// <summary>
/// Writes down every span of every source, and the labels of every measurement of Portaqor, while it lives, so that they can be searched like a log.
/// The listeners belong to the process, so what tests that run beside it cause is in it too.
/// </summary>
public sealed class TelemetryRecorder : IDisposable
{
    private readonly ConcurrentQueue<string> _entries = new();
    private readonly ActivityListener _spans;
    private readonly MeterListener _measurements = new();

    /// <summary>Listens from now on.</summary>
    public TelemetryRecorder()
    {
        _spans = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Keep,
        };
        ActivitySource.AddActivityListener(_spans);
        _measurements.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("Portaqor", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
        };
        _measurements.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Keep(instrument, tags));
        _measurements.SetMeasurementEventCallback<int>((instrument, _, tags, _) => Keep(instrument, tags));
        _measurements.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Keep(instrument, tags));
        _measurements.Start();
    }

    /// <summary>Drops what was recorded, for a test that measures the memory of the product.</summary>
    public void Clear() => _entries.Clear();

    /// <summary>One line for each span and measurement.</summary>
    public override string ToString() => string.Join('\n', _entries);

    /// <inheritdoc />
    public void Dispose()
    {
        _spans.Dispose();
        _measurements.Dispose();
    }

    private void Keep(Activity span)
    {
        var line = new StringBuilder($"{span.Source.Name} {span.OperationName} {span.DisplayName} {span.StatusDescription}");
        foreach (var (key, value) in span.TagObjects) line.Append(' ').Append(key).Append('=').Append(value);
        foreach (var (key, value) in span.Baggage) line.Append(' ').Append(key).Append('=').Append(value);
        foreach (var happened in span.Events)
        {
            line.Append(' ').Append(happened.Name);
            foreach (var (key, value) in happened.Tags) line.Append(' ').Append(key).Append('=').Append(value);
        }

        _entries.Enqueue(line.ToString());
    }

    private void Keep(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var line = new StringBuilder(instrument.Name);
        foreach (var (key, value) in tags) line.Append(' ').Append(key).Append('=').Append(value);
        _entries.Enqueue(line.ToString());
    }
}
