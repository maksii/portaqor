using System.Collections.Concurrent;

namespace Portaqor.Threshold;

/// <summary>
/// Runs an action at once, but for one name at most once a second: what comes sooner is done together at the end of that second. Otherwise a contact
/// could make every instance read everything again with each call.
/// </summary>
internal sealed class Throttle(TimeProvider time) : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    public void Run(string name, Action action)
    {
        var slot = _slots.GetOrAdd(name, static _ => new Slot());
        lock (slot)
        {
            if (slot.Timer is not null)
            {
                slot.Next = action;
                return;
            }

            slot.Timer = time.CreateTimer(_ => End(slot), null, Pause, Timeout.InfiniteTimeSpan);
        }

        action();
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
        {
            lock (slot) slot.Timer?.Dispose();
        }
    }

    private static void End(Slot slot)
    {
        Action? next;
        lock (slot)
        {
            (next, slot.Next) = (slot.Next, null);
            if (next is null)
            {
                slot.Timer?.Dispose();
                slot.Timer = null;
            }
            else
            {
                slot.Timer?.Change(Pause, Timeout.InfiniteTimeSpan);
            }
        }

        next?.Invoke();
    }

    private sealed class Slot
    {
        public ITimer? Timer { get; set; }

        public Action? Next { get; set; }
    }
}
