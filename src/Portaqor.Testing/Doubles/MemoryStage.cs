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
        if (_current.Value is { } work) work.Add(change, take, giveBack);
        else
        {
            take?.Invoke();
            change();
        }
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
    private readonly Dictionary<JobDouble, (int Inputs, bool Cancelled)> _jobs = [];
    private readonly List<(Action Take, Action? GiveBack)> _conditions = [];

    public void Add(Action change, Action? take, Action? giveBack)
    {
        lock (_lock)
        {
            _changes.Add(change);
            if (take is not null) _conditions.Add((take, giveBack));
        }
    }

    /// <summary>Check all inputs and cancellations together before publishing any changes.</summary>
    public void AddJobChange(JobDouble job, Action change, bool input)
    {
        lock (_lock)
        {
            var pending = _jobs.GetValueOrDefault(job);
            if (input && pending.Cancelled)
                _conditions.Add((() => throw new PortaqorException(ErrorCode.Conflict, $"Job {job.Id} has ended."), null));
            _jobs[job] = input ? (pending.Inputs + 1, pending.Cancelled) : (pending.Inputs, true);
            _changes.Add(change);
        }
    }

    public void Apply()
    {
        lock (_lock)
        {
            if (_jobs.Count == 0) ApplyChanges();
            else if (_jobs.Count == 1) WithLocks([_jobs.Keys.First()]);
            else WithLocks([.. _jobs.Keys.OrderBy(job => job.Id)]);
        }
    }

    private void WithLocks(ReadOnlySpan<JobDouble> jobs)
    {
        if (jobs.IsEmpty)
        {
            ApplyChanges();
            return;
        }

        var job = jobs[0];
        lock (job.RowLock)
        {
            var (inputs, cancelled) = _jobs[job];
            if (inputs > 0) job.CheckRoom(inputs);
            if (cancelled) job.ThrowIfTooLateToCancel();
            WithLocks(jobs[1..]);
        }
    }

    private void ApplyChanges()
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
