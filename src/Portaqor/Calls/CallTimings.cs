namespace Portaqor.Calls;

/// <summary>Where the time of a call goes. The rest is consumer code and Portaqor itself.</summary>
internal enum CallPart
{
    /// <summary>With the requests to Dataverse and services that a decision needs.</summary>
    Authorization,
    Dataverse,
    Service,
    Database,
}

/// <summary>
/// Adds up the wall-clock time of each part. Parallel work of one part counts once, so the parts can be compared with the length of
/// the call. Safe for concurrent use.
/// </summary>
internal sealed class CallTimings(TimeProvider time)
{
    private static readonly AsyncLocal<bool> InAuthorization = new();

    private readonly Lock _lock = new();
    private readonly int[] _active = new int[4];
    private readonly long[] _since = new long[4];
    private readonly TimeSpan[] _total = new TimeSpan[4];

    public long StartedAt { get; } = time.GetTimestamp();

    public TimeSpan Elapsed => time.GetElapsedTime(StartedAt);

    public TimeSpan this[CallPart part]
    {
        get
        {
            lock (_lock) return _total[(int)part] + (_active[(int)part] > 0 ? time.GetElapsedTime(_since[(int)part]) : TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Measures until the result is disposed. Inside <see cref="CallPart.Authorization"/> the other parts are not counted. Use it with
    /// <c>using</c> in an async method, so that the mark of the authorization ends there.
    /// </summary>
    public Measurement Measure(CallPart part)
    {
        if (InAuthorization.Value) return default;
        if (part is CallPart.Authorization) InAuthorization.Value = true;
        lock (_lock)
        {
            if (_active[(int)part]++ == 0) _since[(int)part] = time.GetTimestamp();
        }

        return new Measurement(this, part);
    }

    private void End(CallPart part)
    {
        if (part is CallPart.Authorization) InAuthorization.Value = false;
        lock (_lock)
        {
            if (--_active[(int)part] == 0) _total[(int)part] += time.GetElapsedTime(_since[(int)part]);
        }
    }

    internal readonly struct Measurement(CallTimings? timings, CallPart part) : IDisposable
    {
        public void Dispose() => timings?.End(part);
    }
}
