using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace Portaqor.Scry;

/// <summary>
/// What waits to be stored for staff. Adding never waits: while the database is slow or away, the oldest entries are dropped and counted.
/// </summary>
internal sealed class JournalQueue
{
    private const int MostProblems = 5000;
    private const int MostEntries = 10_000;

    // Reasons and sites are few, so this cannot grow.
    private readonly Dictionary<(string Environment, string Site, string Reason), long> _refusals = [];
    private readonly Channel<RequestProblem> _problems;
    private readonly Channel<LogEntry> _entries;
    private long _dropped;

    public JournalQueue()
    {
        // Two queues, so that jobs that log much cannot push out the denials.
        _problems = Create<RequestProblem>(MostProblems, "problem");
        _entries = Create<LogEntry>(MostEntries, "log_entry");
    }

    public ChannelReader<RequestProblem> Problems => _problems.Reader;

    public ChannelReader<LogEntry> Entries => _entries.Reader;

    public void Add(RequestProblem problem) => _problems.Writer.TryWrite(problem);

    public void Add(LogEntry entry) => _entries.Writer.TryWrite(entry);

    public void AddRefusals(string environment, string site, string reason, long calls)
    {
        var key = (environment, site, reason);
        lock (_refusals) _refusals[key] = _refusals.GetValueOrDefault(key) + calls;
    }

    /// <summary>All counted refusals. Whoever cannot store them adds them again.</summary>
    public IReadOnlyList<((string Environment, string Site, string Reason) Key, long Calls)> TakeRefusals()
    {
        lock (_refusals)
        {
            var taken = _refusals.Select(entry => (entry.Key, entry.Value)).ToList();
            _refusals.Clear();
            return taken;
        }
    }

    public void CountDropped(int count, string kind)
    {
        Interlocked.Add(ref _dropped, count);
        ScryMetrics.Dropped.Add(count, new KeyValuePair<string, object?>("kind", kind));
    }

    /// <summary>How many were lost since the last time.</summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);

    private Channel<T> Create<T>(int most, string kind) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(most) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true }, _ => CountDropped(1, kind));
}

/// <summary>A denied or failed request, for the table <c>request_problem</c>. Every text is redacted.</summary>
internal sealed record RequestProblem
{
    public required Guid Id { get; init; }

    /// <summary>From <see cref="TimeProvider.GetTimestamp"/>.</summary>
    public required long At { get; init; }

    public required string Environment { get; init; }

    public required string Site { get; init; }

    public required string Operation { get; init; }

    public required string OriginatorKind { get; init; }

    public Guid? ContactId { get; init; }

    public string? OriginatorName { get; init; }

    public required string Code { get; init; }

    public required short Status { get; init; }

    public string? Rule { get; init; }

    public string? Reason { get; init; }

    public RowReference? Record { get; init; }

    public required int DurationMs { get; init; }

    /// <summary>JSON with the milliseconds of each part.</summary>
    public required string Timing { get; init; }

    public required string Reference { get; init; }

    public string? TraceId { get; init; }
}

/// <summary>Numbers about all calls. The names of the environment, site and work are from the registration, so there are only a few series.</summary>
internal static class ScryMetrics
{
    public static Histogram<double> Duration { get; } = Telemetry.Meter.CreateHistogram(
        "portaqor.call.duration", "s", "Calls of pages and attempts of jobs by their outcome.", advice: Telemetry.Seconds);

    public static Counter<double> Time { get; } = Telemetry.Meter.CreateCounter<double>(
        "portaqor.call.time", "s", "Where the time of calls went: authorization, dataverse, service, database or code.");

    public static Counter<long> Refused { get; } = Telemetry.Meter.CreateCounter<long>(
        "portaqor.call.refused", "{call}", "Calls that were refused before it was known who asks.");

    public static Counter<long> Dropped { get; } = Telemetry.Meter.CreateCounter<long>(
        "portaqor.journal.dropped", "{entry}", "Entries for the staff page that were lost, because the database was too slow or refused them.");
}
