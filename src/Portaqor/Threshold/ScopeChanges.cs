using Portaqor.Configuration;

namespace Portaqor.Threshold;

/// <summary>
/// A scope with its own interval can outlive a record cache entry, or use no record cache at all.
/// Remember changes since its rule ran. One fixed-size index per instance, only for hosts with such scopes.
/// It holds no identities. Collisions can only ask for an earlier check, never lose a change.
/// </summary>
internal sealed class ScopeChanges
{
    private const int Slots = 16384;
    private readonly long[] _changed = new long[Slots];
    private readonly bool[] _joined = new bool[Slots];
    private readonly Lock _lock = new();
    private long _sequence;
    private long _all;

    public long Version => Volatile.Read(ref _sequence);

    public void All() => Mark(ref _all);

    public void Environment(EnvironmentRuntime environment) => Mark(ref _changed[Slot(environment)]);

    public void Site(SiteRuntime site) => Mark(ref _changed[Slot(site)]);

    public void Contact(SiteRuntime site, Guid contact) => Mark(ref _changed[Slot((site, contact))]);

    public void Row(EnvironmentRuntime environment, string table, Guid? id)
    {
        var index = Slot((environment, table));
        Mark(ref _changed[id.HasValue ? Slot((environment, table, id.Value)) : index]);
        // A join can depend on any row of the related table. Refresh retained scopes even if the
        // original predicate has since been evicted from the record cache.
        if (Volatile.Read(ref _joined[index])) Environment(environment);
    }

    public bool Changed(long version, SiteRuntime site, Guid? contact, string? table, ScopeKey key)
    {
        if (version == Version) return false;
        if (Volatile.Read(ref _all) > version || After(site.Environment) || After(site)) return true;
        if (contact is { } id && After((site, id))) return true;
        return table is not null && (After((site.Environment, table)) || After((site.Environment, table, Guid.ParseExact(key.Value, "D"))));

        bool After<T>(T value) => Volatile.Read(ref _changed[Slot(value)]) > version;
    }

    // Register the original filter before a planner can resolve a link into a list of IDs.
    public void Observe(EnvironmentRuntime environment, RowPredicate where)
    {
        switch (where)
        {
            case RowPredicate.Exists link:
                Volatile.Write(ref _joined[Slot((environment, link.Table))], true);
                if (link.Through is { } through) Volatile.Write(ref _joined[Slot((environment, through.Table))], true);
                Observe(environment, link.Where);
                break;
            case RowPredicate.And all:
                foreach (var item in all.Items) Observe(environment, item);
                break;
            case RowPredicate.Or any:
                foreach (var item in any.Items) Observe(environment, item);
                break;
            case RowPredicate.AsStored stored:
                Observe(environment, stored.Where);
                break;
        }
    }

    private static int Slot<T>(T value) => EqualityComparer<T>.Default.GetHashCode(value!) & (Slots - 1);

    // Publish the slot before the sequence. A check starting in between will see this change next time.
    private void Mark(ref long slot)
    {
        lock (_lock)
        {
            var next = _sequence + 1;
            Volatile.Write(ref slot, next);
            Volatile.Write(ref _sequence, next);
        }
    }
}
