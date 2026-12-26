using System.Collections.Concurrent;

namespace Portaqor.Pipeline;

/// <summary>
/// Counts calls in the memory of this instance: at most so many in any minute, estimated from the running and the last window, so nobody
/// gets twice the limit at the change of a minute. Safe for concurrent use.
/// </summary>
/// <remarks>
/// With <paramref name="capacity"/> different callers in one minute, all further ones share a single count. Forgetting them would mean no
/// limit at the very moment of an attack.
/// </remarks>
internal sealed class CallLimiter<TKey>(TimeProvider time, int capacity = 100_000) where TKey : notnull
{
    private readonly Lock _lock = new();
    private volatile Window _window = new(long.MinValue, new());

    /// <summary>Counts a call. Null when it is allowed, else the time after which the next one can be. A refused call does not count.</summary>
    public TimeSpan? Take(TKey key, int limit)
    {
        // The clock of the machine can be set back, this one cannot.
        var minutes = time.GetTimestamp() / (60.0 * time.TimestampFrequency);
        var window = Current((long)Math.Floor(minutes));
        var elapsed = Math.Clamp(minutes - window.Number, 0, 1);
        var counter = window.Of(key, capacity);
        lock (counter)
        {
            if (SlidingWindow.Estimate(counter.Hits + 1, counter.Before, elapsed) <= limit)
            {
                counter.Hits++;
                return null;
            }

            return SlidingWindow.Pause(counter.Hits, counter.Before, elapsed, limit, TimeSpan.FromMinutes(1));
        }
    }

    private Window Current(long number)
    {
        var window = _window;
        if (window.Number >= number) return window;
        lock (_lock)
        {
            if (_window.Number < number) _window = new Window(number, _window.Number == number - 1 ? _window.Counters : new());
            return _window;
        }
    }

    private sealed class Counter(int before)
    {
        /// <summary>In the window before.</summary>
        public int Before { get; } = before;

        public int Hits { get; set; }
    }

    private sealed class Window(long number, ConcurrentDictionary<TKey, Counter> before)
    {
        private readonly Counter _shared = new(0);
        private int _count;

        public long Number { get; } = number;

        public ConcurrentDictionary<TKey, Counter> Counters { get; } = new();

        // Not a copy of the last window: it lives as long as this one and no longer.
        private ConcurrentDictionary<TKey, Counter> Before { get; } = before;

        public Counter Of(TKey key, int capacity)
        {
            if (Counters.TryGetValue(key, out var counter)) return counter;
            if (Volatile.Read(ref _count) >= capacity) return _shared;
            counter = new Counter(Before.TryGetValue(key, out var last) ? last.Hits : 0);
            if (!Counters.TryAdd(key, counter)) return Counters[key];
            Interlocked.Increment(ref _count);
            return counter;
        }
    }
}

/// <summary>The estimate that both limiters use: the running window, and the part of the last one that still lies in the past minute.</summary>
internal static class SlidingWindow
{
    /// <param name="hits">In the running window, with the call in question.</param>
    /// <param name="previous">In the window before.</param>
    /// <param name="elapsed">Part of the running window that is over, from 0 to 1.</param>
    public static double Estimate(int hits, int previous, double elapsed) => hits + (previous * (1 - elapsed));

    /// <summary>When the estimate is low enough for one more call, if nobody calls until then. At least a second.</summary>
    public static TimeSpan Pause(int hits, int previous, double elapsed, int limit, TimeSpan window)
    {
        // Within this window the last one fades. After its end this one does.
        var at = hits + 1 <= limit ? 1 - ((double)(limit - hits - 1) / Math.Max(previous, 1)) : 2 - ((double)(limit - 1) / hits);
        return TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((at - elapsed) * window.TotalSeconds)));
    }
}
