using System.Collections.Concurrent;

namespace Portaqor.Performance.Endurance;

internal enum WorkKind
{
    Job,
    Upload,
    Hook,
    Create,
    Tick,
}

/// <summary>Everything that the world outside the product saw of one piece of work.</summary>
internal sealed class WorkItem(string marker, WorkKind kind)
{
    public string Marker => marker;

    public WorkKind Kind => kind;

    /// <summary>When the product said yes: 200 or 202. Null when it never did.</summary>
    public DateTimeOffset? AcceptedAt { get; set; }

    public Guid? JobId { get; set; }

    public string? Contact { get; set; }

    /// <summary>The webhook-id values of the webhooks that ended it. More than one means that a last step was stored twice.</summary>
    public HashSet<string> Deliveries { get; } = new(StringComparer.Ordinal);

    public HashSet<Guid> Jobs { get; } = [];

    /// <summary>The idempotency keys of the effects outside. More than one means that two jobs did the work.</summary>
    public HashSet<string> EffectKeys { get; } = new(StringComparer.Ordinal);

    public int Effects { get; set; }

    /// <summary>Effects that arrived after the webhook that ends the work.</summary>
    public int LateEffects { get; set; }

    /// <summary>The state of the job as the page saw it, and why.</summary>
    public string? State { get; set; }

    public string? Reason { get; set; }

    public bool IsEndedBadly => State is "failed" or "cancelled" or "denied";
}

/// <summary>One line of the report about work that is wrong.</summary>
internal sealed record Fault(string Problem, string Marker, string Kind, DateTimeOffset? AcceptedAt, Guid? Job, string? State, string? Reason);

/// <summary>The comparison of accepted and finished work.</summary>
internal sealed record Accounts(
    IReadOnlyDictionary<string, int> Accepted, IReadOnlyDictionary<string, int> Lost, IReadOnlyDictionary<string, int> Twice, int Unfinished,
    int FilesLostAndSaid, int RepeatedEffects, int LateEffects, int Ticks, int ChangesCreated, int ChangesDeleted, int ChangesMissed,
    IReadOnlyList<Fault> Faults)
{
    public int LostTotal => Lost.Values.Sum() + ChangesMissed;

    public int TwiceTotal => Twice.Values.Sum();
}

/// <summary>
/// The ledger of one run. The product never sees it: it is fed by the answers to the load generator, by the outside service and the webhook receiver,
/// and at the end by what the fake Dataverse holds.
/// </summary>
internal sealed class Ledger
{
    private readonly ConcurrentDictionary<string, WorkItem> _work = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Guid> _changes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _deleted = [];
    private readonly HashSet<Guid> _reportedDeleted = [];
    private readonly List<(string Kind, DateTimeOffset At)> _breaks = [];

    public void Accept(string marker, WorkKind kind, DateTimeOffset at, Guid? job = null, string? contact = null) => Change(marker, kind, item =>
    {
        item.AcceptedAt ??= at;
        item.JobId ??= job;
        item.Contact ??= contact;
    });

    public void Effect(string marker, WorkKind kind, string key) => Change(marker, kind, item =>
    {
        item.Effects++;
        item.EffectKeys.Add(key);
        if (item.Deliveries.Count > 0) item.LateEffects++;
    });

    public void Done(string marker, WorkKind kind, string webhookId, Guid job)
    {
        // Each run of the schedule is its own piece of work.
        if (kind == WorkKind.Tick) marker = $"tick-{job:N}";
        Change(marker, kind, item =>
        {
            item.Deliveries.Add(webhookId);
            item.Jobs.Add(job);
        });
    }

    public void State(string marker, string state, string? reason)
    {
        if (_work.TryGetValue(marker, out var item))
            lock (_lock) (item.State, item.Reason) = (state, reason);
    }

    /// <summary>Something was broken on purpose. Only a killed PostgreSQL may lose waiting temporary files.</summary>
    public void Broke(string kind, DateTimeOffset at)
    {
        lock (_lock) _breaks.Add((kind, at));
    }

    public void ChangeCreated(string marker, Guid id)
    {
        lock (_lock) _changes[marker] = id;
    }

    public void ChangeDeleted(Guid id)
    {
        lock (_lock) _deleted.Add(id);
    }

    public void ChangesReported(ChangeReport report)
    {
        lock (_lock)
        {
            _reported.UnionWith(report.Changed);
            _reportedDeleted.UnionWith(report.Deleted);
        }
    }

    /// <summary>A change that was reported and is not yet deleted, or null.</summary>
    public Guid? DeletableChange()
    {
        lock (_lock)
        {
            foreach (var (marker, id) in _changes)
                if (_reported.Contains(marker) && !_deleted.Contains(id)) return id;
            return null;
        }
    }

    /// <summary>Accepted work that is not finished and whose job did not end badly, with its job. Creates are checked at the end.</summary>
    public IReadOnlyList<WorkItem> Open()
    {
        lock (_lock)
            return [.. _work.Values.Where(item => item is { AcceptedAt: not null, Deliveries.Count: 0, IsEndedBadly: false } && item.Kind != WorkKind.Create)];
    }

    public int OpenChanges()
    {
        lock (_lock) return _changes.Keys.Count(marker => !_reported.Contains(marker)) + _deleted.Count(id => !_reportedDeleted.Contains(id));
    }

    /// <summary>Compares. <paramref name="created"/> holds the names of the rows that calls created in Dataverse, one entry for each row.</summary>
    public Accounts Reconcile(IEnumerable<string> created)
    {
        var rows = created.GroupBy(name => name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var accepted = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var lost = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var twice = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var faults = new List<Fault>();
        int unfinished = 0, files = 0, repeated = 0, late = 0, ticks = 0;
        lock (_lock)
        {
            foreach (var item in _work.Values.OrderBy(item => item.AcceptedAt).ThenBy(item => item.Marker, StringComparer.Ordinal))
            {
                var name = item.Kind.ToString().ToLowerInvariant();
                if (item.AcceptedAt is not null) Count(accepted, name);
                if (item.Kind == WorkKind.Tick) ticks++;
                repeated += Math.Max(0, item.Effects - item.EffectKeys.Count);
                late += item.LateEffects;
                var copies = rows.GetValueOrDefault(item.Marker);
                if (item.Deliveries.Count > 1 || item.Jobs.Count > 1 || item.EffectKeys.Count > 1 || copies > 1)
                {
                    Count(twice, name);
                    Add("twice", item);
                }

                if (item.Kind == WorkKind.Create)
                {
                    if (item.AcceptedAt is not null && copies == 0) Lose("lost", item);
                }
                else if (item.Deliveries.Count > 0)
                {
                    // The last step was stored, so the step before it was too: its effect must have arrived.
                    if (item.Kind != WorkKind.Tick && item.Effects == 0) Lose("finished without its effect", item);
                }
                else if (item.AcceptedAt is { } at)
                {
                    if (item.Kind == WorkKind.Upload && item.State == "failed" && item.Reason?.Contains("upload the file again", StringComparison.Ordinal) == true
                        && _breaks.Any(broken => broken.Kind == "pg-kill" && broken.At >= at))
                    {
                        files++;
                    }
                    else if (item.State is null or "queued" or "running" or "waiting" or "succeeded")
                    {
                        unfinished++;
                        Add("unfinished", item);
                    }
                    else
                    {
                        Lose("lost", item);
                    }
                }
            }

            // A creation whose answer was not known is not in the books, and still makes one row at most.
            foreach (var marker in rows.Where(row => row.Value > 1 && !_work.ContainsKey(row.Key)).Select(row => row.Key).Order(StringComparer.Ordinal))
            {
                Count(twice, "create");
                if (faults.Count < 50) faults.Add(new Fault("twice", marker, nameof(WorkKind.Create), null, null, null, null));
            }

            var missed = _changes.Keys.Count(marker => !_reported.Contains(marker)) + _deleted.Count(id => !_reportedDeleted.Contains(id));
            return new Accounts(accepted, lost, twice, unfinished, files, repeated, late, ticks, _changes.Count, _deleted.Count, missed, faults);
        }

        void Lose(string problem, WorkItem item)
        {
            Count(lost, item.Kind.ToString().ToLowerInvariant());
            Add(problem, item);
        }

        void Add(string problem, WorkItem item)
        {
            if (faults.Count < 50) faults.Add(new Fault(problem, item.Marker, item.Kind.ToString(), item.AcceptedAt, item.JobId, item.State, item.Reason));
        }

        static void Count(SortedDictionary<string, int> counts, string name) => counts[name] = counts.GetValueOrDefault(name) + 1;
    }

    private void Change(string marker, WorkKind kind, Action<WorkItem> change)
    {
        var item = _work.GetOrAdd(marker, name => new WorkItem(name, kind));
        lock (_lock) change(item);
    }
}
