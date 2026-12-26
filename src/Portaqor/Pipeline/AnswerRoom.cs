using Portaqor.Configuration;

namespace Portaqor.Pipeline;

/// <summary>
/// How many bytes of answers may wait for callers who have not taken them yet, for one caller and for all on this instance. A page can choose to
/// take nothing, and the web server's own minimum speed allows hours for a large answer. Visitors, and callers that no call knows, have together
/// no more than the share that public work has of everything (<c>Limits:PublicCapacityPercent</c>), so that they cannot take the room of those
/// who are signed in. Singleton.
/// </summary>
internal sealed class AnswerRoom(long ofAll, int publicPercent = 20)
{
    private const long OfOneCaller = 8 << 20;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _held = new(StringComparer.Ordinal);
    private readonly long _ofPublic = ofAll * publicPercent / 100;
    private long _all;
    private long _public;

    public AnswerRoom() : this(ForThisProcess)
    {
    }

    public static long ForThisProcess => ForMemory(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>
    /// Half of the memory that the process may use, and at least 32 MB. Less turns normal use away: on a slow line an answer waits here from its
    /// first byte to its last, and readers of lists at once add up to hundreds of MB. It is meant for a container of 1 GiB or more; in a smaller one
    /// what the process needs besides leaves no room for this.
    /// </summary>
    public static long ForMemory(long memory) => Math.Max(32L << 20, memory / 2);

    /// <summary>All that is held now.</summary>
    public long Held
    {
        get
        {
            lock (_lock) return _all;
        }
    }

    /// <summary>
    /// The caller holds all that one may, so another call of theirs is refused before it does anything. Who has a little room left is let in:
    /// most answers are small and need none, and nobody knows the size of an answer before the call has run. An answer that then finds no room is
    /// refused at its end, at the cost of one call of those that the caller may make.
    /// </summary>
    public bool IsFull(string caller)
    {
        lock (_lock) return _held.GetValueOrDefault(caller) >= OfOneCaller;
    }

    /// <summary>
    /// False when the caller, everybody together, or all public callers would hold too much. Who holds nothing may have one answer of any size,
    /// else an answer larger than the bound could never be sent; the same when nobody holds anything.
    /// </summary>
    public bool TryHold(string caller, long bytes, bool isPublic)
    {
        lock (_lock)
        {
            var mine = _held.GetValueOrDefault(caller);
            if ((mine > 0 && mine + bytes > OfOneCaller) || (_all > 0 && _all + bytes > ofAll)) return false;
            if (isPublic && _public > 0 && _public + bytes > _ofPublic) return false;
            _held[caller] = mine + bytes;
            _all += bytes;
            if (isPublic) _public += bytes;
            return true;
        }
    }

    public void Release(string caller, long bytes, bool isPublic)
    {
        if (bytes == 0) return;
        lock (_lock)
        {
            _all -= bytes;
            if (isPublic) _public -= bytes;
            if (_held[caller] == bytes) _held.Remove(caller);
            else _held[caller] -= bytes;
        }
    }
}
