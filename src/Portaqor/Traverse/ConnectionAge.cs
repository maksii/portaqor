namespace Portaqor.Traverse;

/// <summary>
/// How long PostgreSQL has answered this instance without a break. Measured by the calls of the engine itself with the monotonic clock. Safe for
/// concurrent use.
/// </summary>
internal sealed class ConnectionAge(TimeProvider time)
{
    /// <summary>The engine asks every few seconds. A longer silence means that the process stood still, and that is a break too.</summary>
    private static readonly TimeSpan LongestGap = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private long? _since;
    private long _last;

    public TimeSpan Value
    {
        get
        {
            lock (_lock) return _since is { } since && time.GetElapsedTime(_last) <= LongestGap ? time.GetElapsedTime(since) : TimeSpan.Zero;
        }
    }

    public void Answered()
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (_since is null || time.GetElapsedTime(_last, now) > LongestGap) _since = now;
            _last = now;
        }
    }

    /// <returns>True for the first failure after an answer, so that an outage is logged once.</returns>
    public bool Failed()
    {
        lock (_lock)
        {
            var isFirst = _since is not null || _last == 0;
            _since = null;
            _last = time.GetTimestamp();
            return isFirst;
        }
    }
}
