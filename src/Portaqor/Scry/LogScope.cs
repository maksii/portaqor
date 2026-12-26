using System.Collections;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;

namespace Portaqor.Scry;

/// <summary>
/// What every log entry of a call carries. It also keeps the entries of a request until its end, because only those of a denial or failure are stored.
/// </summary>
internal sealed class LogScope(CallState call) : IReadOnlyList<KeyValuePair<string, object?>>
{
    private const int MostEntries = 50;

    private readonly Lock _lock = new();
    private readonly string _originator = OriginatorText.Of(call);
    private Queue<LogEntry>? _entries = new();

    private LogOrigin? _origin;

    public CallState Call => call;

    /// <summary>What an entry keeps of its call. Not the call: it holds the input, and many entries can wait to be stored.</summary>
    public LogOrigin Origin => _origin ??= new(
        call.Site.Environment.Name, call.Site.Name, call.Originator, call.Reference, call.Lease?.JobId, call.Lease?.Attempt, call.Name);

    public int Count => 7;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new("Reference", call.Reference),
        1 => new("Environment", call.Site.Environment.Name),
        2 => new("Site", call.Site.Name),
        // The ID of a contact, never a name.
        3 => new("Originator", _originator),
        4 => new("Work", call.Name),
        5 => new("JobId", call.Lease?.JobId),
        6 => new("ElapsedMs", (long)call.Timings.Elapsed.TotalMilliseconds),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return this[i];
    }

    /// <summary>For the console, which does not list the values of a scope.</summary>
    public override string ToString() => string.Join(' ', this.Select(value => $"{value.Key}:{value.Value}"));

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <returns>False when the entry has to be stored now: it belongs to a job, or to a request that has failed already.</returns>
    public bool TryKeep(LogEntry entry)
    {
        if (call.Lease is not null) return false;
        lock (_lock)
        {
            if (_entries is null) return false;
            if (_entries.Count == MostEntries) _entries.Dequeue();
            _entries.Enqueue(entry);
            return true;
        }
    }

    /// <summary>The request was denied or failed. What was kept is stored, and what still comes as well.</summary>
    public IReadOnlyCollection<LogEntry> Release()
    {
        lock (_lock)
        {
            IReadOnlyCollection<LogEntry> entries = _entries ?? [];
            _entries = null;
            return entries;
        }
    }
}

/// <summary>Where a log entry comes from.</summary>
internal sealed record LogOrigin(string Environment, string Site, Originator Originator, string Reference, Guid? JobId, int? Attempt, string Work);

/// <summary>One log entry before redaction, which happens when it is stored.</summary>
/// <param name="Origin">The call that wrote it.</param>
/// <param name="At">From <see cref="TimeProvider.GetTimestamp"/>.</param>
/// <param name="Level">Its level.</param>
/// <param name="Category">Name of the logger.</param>
/// <param name="EventId">Number of the event.</param>
/// <param name="Message">At most <see cref="LogCapture.LongestMessage"/> characters.</param>
/// <param name="Exception">With its causes, or null.</param>
internal sealed record LogEntry(LogOrigin Origin, long At, LogLevel Level, string Category, int EventId, string Message, Exception? Exception);
