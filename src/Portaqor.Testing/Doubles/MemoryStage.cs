namespace Portaqor.Testing;

/// <summary>Holds back what a handler stores until its operation or step has succeeded, as the unit of work of the engine does.</summary>
internal sealed class MemoryStage
{
    private readonly AsyncLocal<MemoryWork?> _current = new();

    /// <summary>What the code that runs now stores together. Null: everything is stored at once.</summary>
    public MemoryWork? Current => _current.Value;

    /// <param name="change">Cannot fail.</param>
    /// <param name="take">Comes before every change of the work, and fails the whole work when it throws.</param>
    /// <param name="giveBack">Undoes it when another one fails.</param>
    public void Add(Action change, Action? take = null, Action? giveBack = null)
    {
        var work = _current.Value ?? new MemoryWork();
        work.Add(change, take, giveBack);
        if (_current.Value is null) work.Apply();
    }

    /// <summary>Nothing is stored yet when this returns: the caller applies the work, or forgets it.</summary>
    public async Task<T> CollectAsync<T>(MemoryWork work, Func<Task<T>> run)
    {
        // Set inside an async method, so it ends with this method and never reaches the caller.
        _current.Value = work;
        return await run();
    }
}

/// <summary>What an operation or a step stores together, or nothing of it.</summary>
internal sealed class MemoryWork
{
    private readonly Lock _lock = new();
    private readonly List<Action> _changes = [];
    private readonly List<(Action Take, Action? GiveBack)> _conditions = [];

    public void Add(Action change, Action? take, Action? giveBack)
    {
        lock (_lock)
        {
            _changes.Add(change);
            if (take is not null) _conditions.Add((take, giveBack));
        }
    }

    public void Apply()
    {
        lock (_lock)
        {
            var taken = 0;
            try
            {
                for (; taken < _conditions.Count; taken++) _conditions[taken].Take();
            }
            catch
            {
                while (taken-- > 0) _conditions[taken].GiveBack?.Invoke();
                throw;
            }

            foreach (var change in _changes) change();
        }
    }
}
