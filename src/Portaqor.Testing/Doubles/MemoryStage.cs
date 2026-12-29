namespace Portaqor.Testing;

/// <summary>Holds back what a handler stores until its operation or step has succeeded, as the unit of work of the engine does.</summary>
internal sealed class MemoryStage
{
    private readonly AsyncLocal<List<Action>?> _current = new();

    /// <summary>What the code that runs now stores together. Null: everything is stored at once.</summary>
    public List<Action>? Current => _current.Value;

    public void Add(Action change)
    {
        if (_current.Value is not { } changes)
        {
            change();
            return;
        }

        lock (changes) changes.Add(change);
    }

    /// <summary>Nothing is stored yet when this returns: the caller applies the changes, or forgets them.</summary>
    public async Task<T> CollectAsync<T>(List<Action> changes, Func<Task<T>> run)
    {
        // Set inside an async method, so it ends with this method and never reaches the caller.
        _current.Value = changes;
        return await run();
    }

    public static void Apply(List<Action> changes)
    {
        lock (changes)
        {
            foreach (var change in changes) change();
        }
    }
}
