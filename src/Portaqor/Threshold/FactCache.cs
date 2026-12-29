using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>A fact from Dataverse.</summary>
/// <param name="Value">The fact.</param>
/// <param name="NotAfter">It is wrong from this moment on, because a grant starts or ends then. UTC, because Dataverse stores dates.</param>
/// <param name="Keep">False for a negative record check. Return it to the waiting callers and discard any older answer.</param>
internal readonly record struct Fact<T>(T Value, DateTimeOffset? NotAfter = null, bool Keep = true);

/// <summary>A fact and its age.</summary>
/// <param name="Value">The fact.</param>
/// <param name="AsOf">Timestamp of the moment before the first request for it.</param>
internal readonly record struct Known<T>(T Value, long AsOf);

/// <summary>
/// Facts with an age that each caller chooses. Many callers wait for one request, and a fact that was cleared while it was read is never used.
/// Safe for concurrent use.
/// </summary>
/// <remarks>
/// <c>capacity</c>: Sum of <c>weigh</c> over all facts. Beyond it those that nobody has asked for the longest time go.<br/>
/// <c>load</c>: Reads several facts with one request. A key that is missing in the answer fails.<br/>
/// <c>index</c>: Optional secondary indexes. Called under the same lock on insertion (true) and removal (false).
/// </remarks>
internal sealed class FactCache<TKey, T>(
    TimeProvider time,
    long capacity,
    Func<T, int> weigh,
    Func<IReadOnlyList<TKey>, DataversePurpose, CancellationToken, Task<IReadOnlyDictionary<TKey, Fact<T>>>> load,
    Action<TKey, bool>? index = null) where TKey : notnull
{
    /// <summary>A fact is kept fresh as long as somebody asked for it within this time.</summary>
    public static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(1);

    /// <summary>Whoever wants a fact younger than this makes single calls and is no page that stays open. Nothing is kept fresh for him.</summary>
    public static readonly TimeSpan ShortestAge = TimeSpan.FromSeconds(10);

    private const int MostLoads = 3;

    private readonly Lock _lock = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    // Order reads and clears even when they have the same timestamp. A recreated key starts after every previous read.
    private long _sequence;
    private long _clearedAll;
    private long _weight;

    /// <summary>A fact that is at most <paramref name="maxAge"/> old. Zero always asks.</summary>
    /// <exception cref="PortaqorException">What the request failed with. Nothing is remembered then.</exception>
    public async ValueTask<Known<T>> GetAsync(TKey key, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        for (var round = 1; ; round++)
        {
            Loading loading;
            bool joined;
            lock (_lock)
            {
                var entry = EntryOf(key);
                Remember(entry, maxAge);
                if (IsFresh(entry, maxAge)) return new Known<T>(entry.Fact!.Value.Value, entry.AsOf);
                joined = CanJoin(entry, maxAge);
                loading = joined ? entry.Loading! : Start([key], purpose);
                loading.Waiters++;
            }

            var facts = await WaitAsync(loading, cancellationToken);
            // Whoever joined did not see the start, so a slow request can be too old for him when it ends.
            if (facts.TryGetValue(key, out var value) && (!joined || time.GetElapsedTime(loading.AsOf) <= maxAge)) return new Known<T>(value, loading.AsOf);
            if (round == MostLoads) throw ChangedAgain();
        }
    }

    /// <summary>Several facts, each at most <paramref name="maxAge"/> old. Those that are missing are read together.</summary>
    /// <param name="keys">Each one once.</param>
    /// <param name="most">Keys of one request.</param>
    /// <param name="maxAge">Zero always asks for the whole batch and never joins an earlier request.</param>
    /// <param name="purpose">Whose share of the requests is used.</param>
    /// <param name="cancellationToken">Ends the waiting.</param>
    /// <exception cref="PortaqorException">What a request failed with.</exception>
    /// <returns>A new dictionary owned by the caller.</returns>
    public async Task<Dictionary<TKey, T>> GetManyAsync(
        IReadOnlyCollection<TKey> keys, int most, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var found = new Dictionary<TKey, T>(keys.Count);
        Dictionary<TKey, (Entry Entry, Loading? Pending)>? observed = null;
        long checkedAt = 0;
        try
        {
            for (var round = 1; ; round++)
            {
                Dictionary<Loading, bool>? loadings = null;
                lock (_lock)
                {
                    if (observed is not null)
                    {
                        // A clear can affect an earlier answer or a hit while waiting for the other requests.
                        foreach (var (key, read) in observed)
                        {
                            if (Cleared(read.Entry) <= checkedAt) continue;
                            found.Remove(key);
                        }

                        if (found.Count == keys.Count) return found;
                        if (round > MostLoads) throw ChangedAgain();
                    }

                    List<TKey>? missing = null;
                    foreach (var key in keys)
                    {
                        if (observed is not null && found.ContainsKey(key)) continue;
                        var entry = EntryOf(key);
                        Remember(entry, maxAge);
                        if (IsFresh(entry, maxAge)) found.Add(key, entry.Fact!.Value.Value);
                        else if (CanJoin(entry, maxAge)) (loadings ??= []).TryAdd(entry.Loading!, true);
                        else (missing ??= []).Add(key);
                    }

                    // A warm batch needs only the result dictionary. Remember the reads only when we leave the lock to wait.
                    if (missing is not null)
                        foreach (var some in missing.Chunk(most)) (loadings ??= []).Add(Start(some, purpose), false);
                    if (loadings is null) return found;
                    observed ??= new(keys.Count);
                    foreach (var key in keys)
                    {
                        if (round > 1 && found.ContainsKey(key) && observed.ContainsKey(key)) continue;
                        var entry = _entries[key];
                        if (round == 1) entry.Batches++;
                        observed[key] = (entry, entry.Loading);
                    }

                    checkedAt = _sequence;
                    foreach (var loading in loadings.Keys) loading.Waiters++;
                }

                var answers = await Task.WhenAll(loadings.Select(async entry => (entry.Key, IsJoined: entry.Value, Facts: await WaitAsync(entry.Key, cancellationToken))));
                foreach (var (loading, isJoined, facts) in answers)
                {
                    if (isJoined && time.GetElapsedTime(loading.AsOf) > maxAge) continue;
                    // A joined request can include keys nobody asked for here. Use only its own requested answers.
                    foreach (var (key, value) in facts)
                        if (observed.TryGetValue(key, out var read) && read.Pending == loading) found.TryAdd(key, value);
                }
            }
        }
        finally
        {
            if (observed is not null)
            {
                lock (_lock)
                {
                    foreach (var (key, read) in observed)
                    {
                        var entry = read.Entry;
                        if (--entry.Batches == 0 && entry.Fact is null && entry.Loading is null) RemoveEntry(key);
                    }
                }
            }
        }
    }

    /// <summary>Reads these facts again, whatever their age is.</summary>
    public async Task RefreshAsync(IReadOnlyList<TKey> keys, CancellationToken cancellationToken)
    {
        Loading loading;
        lock (_lock)
        {
            List<TKey> known = [.. keys.Where(_entries.ContainsKey)];
            if (known.Count == 0) return;
            loading = Start(known, DataversePurpose.Pages);
            loading.Waiters++;
        }

        await WaitAsync(loading, cancellationToken);
    }

    /// <summary>
    /// Every fact that is still asked for, with the time that is left until it is too old for the most careful caller of the last minute.
    /// </summary>
    public List<(TKey Key, TimeSpan Left)> Active()
    {
        lock (_lock)
        {
            return
            [
                .. from item in _entries
                   let entry = item.Value
                   where entry.Loading is null && entry.Fact is not null && entry.Age > TimeSpan.Zero && time.GetElapsedTime(entry.AskedAt) <= ActiveFor
                   select (item.Key, entry.Stored > Cleared(entry) ? entry.Age - time.GetElapsedTime(entry.AsOf) : TimeSpan.Zero),
            ];
        }
    }

    /// <summary>The fact is no longer true. A request that runs already is not used either.</summary>
    public void Clear(TKey key)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry)) entry.Cleared = ++_sequence;
        }
    }

    /// <summary>A group in an index. Also covers entries still waiting for their first load.</summary>
    public void ClearIndexed<TGroup>(Dictionary<TGroup, HashSet<TKey>> groups, TGroup group) where TGroup : notnull
    {
        lock (_lock)
        {
            if (!groups.TryGetValue(group, out var keys)) return;
            foreach (var key in keys) _entries[key].Cleared = ++_sequence;
        }
    }

    /// <summary>
    /// A table change invalidates every grant that joins it. Remove those keys so a burst of writes
    /// does not keep scanning the same obsolete grants. Pending readers still see the invalidation.
    /// </summary>
    public void ForgetIndexed<TGroup>(Dictionary<TGroup, HashSet<TKey>> groups, TGroup group) where TGroup : notnull
    {
        lock (_lock)
        {
            if (!groups.TryGetValue(group, out var keys)) return;
            // Forget updates this index and the other indexes for the same entries.
            foreach (var key in keys.ToArray()) Forget(key, _entries[key]);
        }
    }

    public void ClearWhere(Func<TKey, bool> isMeant)
    {
        lock (_lock)
        {
            foreach (var (key, entry) in _entries)
            {
                if (isMeant(key)) entry.Cleared = ++_sequence;
            }
        }
    }

    public void ClearAll()
    {
        lock (_lock) _clearedAll = ++_sequence;
    }

    /// <summary>As <see cref="Clear"/>, and the value also leaves the memory. For personal data. Nothing keeps such a fact fresh.</summary>
    public void Forget(TKey key)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry)) Forget(key, entry);
        }
    }

    public void ForgetAll()
    {
        lock (_lock)
        {
            foreach (var (key, entry) in _entries.ToList()) Forget(key, entry);
        }
    }

    private Entry EntryOf(TKey key)
    {
        if (_entries.TryGetValue(key, out var entry)) return entry;
        _entries.Add(key, entry = new Entry { Cleared = ++_sequence });
        index?.Invoke(key, true);
        return entry;
    }

    private void RemoveEntry(TKey key)
    {
        _entries.Remove(key);
        index?.Invoke(key, false);
    }

    private void Forget(TKey key, Entry entry)
    {
        entry.Cleared = ++_sequence;
        _weight -= entry.Fact is { } fact ? weigh(fact.Value) : 0;
        entry.Fact = null;
        // A request that runs has to find out that its answer is not used.
        if (entry.Loading is null && entry.Batches == 0) RemoveEntry(key);
    }

    private static PortaqorException ChangedAgain() => new(ErrorCode.Unavailable, "Facts from Dataverse changed again and again while they were read.");

    private bool IsFresh(Entry entry, TimeSpan maxAge) => entry.Fact is { } known && maxAge > TimeSpan.Zero && entry.Stored > Cleared(entry)
        && time.GetElapsedTime(entry.AsOf) <= maxAge && !IsOver(known);

    private bool CanJoin(Entry entry, TimeSpan maxAge) => maxAge > TimeSpan.Zero && entry.Loading is { } running && running.Started > Cleared(entry)
        && time.GetElapsedTime(running.AsOf) is var runs && runs <= maxAge && runs <= DataverseClient.JoinedFor;

    private long Cleared(Entry entry) => Math.Max(_clearedAll, entry.Cleared);

    private bool IsOver(Fact<T> fact) => fact.NotAfter is { } end && time.GetUtcNow() >= end;

    private void Remember(Entry entry, TimeSpan maxAge)
    {
        entry.AskedAt = time.GetTimestamp();
        if (maxAge < ShortestAge) return;
        if (entry.Age > TimeSpan.Zero && maxAge > entry.Age && time.GetElapsedTime(entry.AgeAskedAt) <= ActiveFor) return;
        entry.Age = maxAge;
        entry.AgeAskedAt = entry.AskedAt;
    }

    private Loading Start(IReadOnlyList<TKey> keys, DataversePurpose purpose)
    {
        var loading = new Loading { AsOf = time.GetTimestamp(), Started = ++_sequence, Keys = keys };
        foreach (var key in keys) _entries[key].Loading = loading;
        // The work belongs to nobody in particular, so it must not carry the log scope or the time measurement of the first caller.
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => RunAsync(loading, keys, purpose), CancellationToken.None);
        return loading;
    }

    private async Task RunAsync(Loading loading, IReadOnlyList<TKey> keys, DataversePurpose purpose)
    {
        try
        {
            var facts = await load(keys, purpose, loading.End.Token);
            foreach (var key in keys)
                if (!facts.ContainsKey(key)) throw new PortaqorException(ErrorCode.Failed, "The answer of Dataverse lacks a fact that was asked for.");
            var usable = new Dictionary<TKey, T>(keys.Count);
            lock (_lock)
            {
                foreach (var key in keys)
                {
                    var fact = facts[key];
                    if (!_entries.TryGetValue(key, out var entry) || loading.Started <= Cleared(entry) || IsOver(fact)) continue;
                    usable.Add(key, fact.Value);
                    if (loading.Started > entry.Stored) Store(entry, fact, loading);
                }

                Forget(loading, keys);
                Trim();
            }

            loading.Done.SetResult(usable);
        }
        catch (Exception exception)
        {
            lock (_lock) Forget(loading, keys);
            loading.Done.SetException(exception is OperationCanceledException && !loading.End.IsCancellationRequested
                ? new PortaqorException(ErrorCode.Unavailable, "Dataverse did not answer in time.", exception)
                : exception);
            // Everybody may have left before the failure.
            _ = loading.Done.Task.Exception;
        }
        finally
        {
            loading.End.Dispose();
        }
    }

    private async Task<IReadOnlyDictionary<TKey, T>> WaitAsync(Loading loading, CancellationToken cancellationToken)
    {
        try
        {
            return await loading.Done.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            var isLast = false;
            lock (_lock)
            {
                if (--loading.Waiters == 0 && !loading.Done.Task.IsCompleted)
                {
                    isLast = true;
                    Forget(loading, loading.Keys);
                }
            }

            // The request ends only when nobody waits any more.
            if (isLast) await EndAsync(loading);
        }
    }

    private static async Task EndAsync(Loading loading)
    {
        try
        {
            await loading.End.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // It has ended at the same moment.
        }
    }

    private void Forget(Loading loading, IEnumerable<TKey> keys)
    {
        foreach (var key in keys)
        {
            if (!_entries.TryGetValue(key, out var entry) || entry.Loading != loading) continue;
            entry.Loading = null;
            if (entry.Fact is null && entry.Batches == 0) RemoveEntry(key);
        }
    }

    private void Store(Entry entry, Fact<T> fact, Loading loading)
    {
        _weight += (fact.Keep ? weigh(fact.Value) : 0) - (entry.Fact is { } old ? weigh(old.Value) : 0);
        entry.Fact = fact.Keep ? fact : null;
        entry.AsOf = loading.AsOf;
        entry.Stored = loading.Started;
    }

    private void Trim()
    {
        if (_weight <= capacity) return;
        foreach (var (key, entry) in _entries.Where(item => item.Value is { Loading: null, Fact: not null }).OrderBy(item => item.Value.AskedAt).ToList())
        {
            if (_weight <= capacity - capacity / 10) return;
            _weight -= entry.Fact is { } fact ? weigh(fact.Value) : 0;
            entry.Fact = null;
            if (entry.Batches == 0) RemoveEntry(key);
        }
    }

    private sealed class Entry
    {
        // While a batch waits for other keys, keep the invalidation counter indexed even after evicting the value.
        public int Batches { get; set; }

        public Fact<T>? Fact { get; set; }

        public long AsOf { get; set; }

        public long Stored { get; set; }

        public long Cleared { get; set; }

        public Loading? Loading { get; set; }

        public long AskedAt { get; set; }

        /// <summary>The smallest age that was asked for in the last minute, and when.</summary>
        public TimeSpan Age { get; set; }

        public long AgeAskedAt { get; set; }
    }

    private sealed class Loading
    {
        public required long AsOf { get; init; }

        public required long Started { get; init; }

        public required IReadOnlyList<TKey> Keys { get; init; }

        public int Waiters { get; set; }

        public CancellationTokenSource End { get; } = new();

        /// <summary>The facts that were still true at the end.</summary>
        public TaskCompletionSource<IReadOnlyDictionary<TKey, T>> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
