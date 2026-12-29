using Portaqor.Definitions;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>The locks of <c>Exclusive</c>, each with the ID of the job or of the operation that holds it.</summary>
internal sealed class MemoryLocks
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Guid> _holders = new(StringComparer.Ordinal);

    /// <summary>The lock that this input needs. It belongs to the environment, like the rows. Null: none.</summary>
    public static string? KeyOf(CallDefinition definition, object input) =>
        definition.LockOf(input) is { } wanted ? $"{definition.Sites.OrderBy(site => site.Name, StringComparer.Ordinal).First().Environment.Name}/{Convert.ToHexStringLower(wanted.Hash)}" : null;

    public Guid? HolderOf(string key)
    {
        lock (_lock) return _holders.TryGetValue(key, out var holder) ? holder : null;
    }

    /// <param name="key">From <see cref="KeyOf"/>.</param>
    /// <param name="holder">Who wants it. It can take it twice.</param>
    /// <param name="from">An operation that hands it over.</param>
    public bool TryTake(string key, Guid holder, Guid? from = null)
    {
        lock (_lock)
        {
            if (_holders.TryGetValue(key, out var other) && other != holder && other != from) return false;
            _holders[key] = holder;
            return true;
        }
    }

    /// <exception cref="PortaqorException">Somebody else has it: the conflict of the engine.</exception>
    public void Take(CallDefinition definition, string key, Guid holder, Guid? from = null)
    {
        if (!TryTake(key, holder, from)) throw ExclusiveLocks.IsBusy(definition);
    }

    /// <summary>Changes nothing when somebody else has it by now.</summary>
    public void Free(string key, Guid holder)
    {
        lock (_lock)
        {
            if (_holders.TryGetValue(key, out var other) && other == holder) _holders.Remove(key);
        }
    }

    /// <summary>After a start that was not stored: the operation that has handed it over frees it at its own end.</summary>
    /// <param name="key">From <see cref="KeyOf"/>.</param>
    /// <param name="holder">Who gives it back.</param>
    /// <param name="to">Who had it before. Null: nobody.</param>
    public void GiveBack(string key, Guid holder, Guid? to)
    {
        lock (_lock)
        {
            if (!_holders.TryGetValue(key, out var other) || other != holder) return;
            if (to is { } before) _holders[key] = before;
            else _holders.Remove(key);
        }
    }
}
