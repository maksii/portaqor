using Microsoft.Extensions.Time.Testing;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

/// <summary>Facts and their age.</summary>
public sealed class FactCacheTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string[]> _loads = [];

    /// <summary>What Dataverse says now, and what happens while it answers.</summary>
    private Func<IReadOnlyList<string>, CancellationToken, Task<Dictionary<string, Fact<int>>>> _source = null!;

    private int _truth = 1;

    public FactCacheTests() => _source = (keys, _) => Task.FromResult(Truth(keys));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Dictionary<string, Fact<int>> Truth(IReadOnlyList<string> keys) => keys.ToDictionary(key => key, _ => new Fact<int>(_truth));

    private FactCache<string, int> Cache(long capacity = 1000) => new(_time, capacity, _ => 1, async (keys, _, cancellationToken) =>
    {
        lock (_loads) _loads.Add([.. keys]);
        return await _source(keys, cancellationToken);
    });

    private static async Task<int> GetAsync(FactCache<string, int> cache, TimeSpan? maxAge = null, string key = "ada", CancellationToken? token = null) =>
        (await cache.GetAsync(key, maxAge ?? Minute, DataversePurpose.Pages, token ?? Token)).Value;

    [Theory]
    [InlineData("clear")]
    [InlineData("forget")]
    [InlineData("bulk")]
    public async Task Secondary_keys_cover_pending_loads_and_leave_with_evictions_failures_and_refusals(string change)
    {
        var index = new Dictionary<int, HashSet<string>> { [0] = [] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counter = 0;
        var cache = new FactCache<string, int>(_time, 10, _ => 1, async (keys, _, token) =>
        {
            var n = ++counter;
            if (n == 1)
            {
                started.SetResult();
                await resume.Task.WaitAsync(token);
            }
            if (keys.Contains("failed")) throw new InvalidOperationException();
            return keys.ToDictionary(key => key, key => new Fact<int>(n, Keep: key != "denied"));
        }, (key, add) =>
        {
            if (add) index[0].Add(key);
            else index[0].Remove(key);
        });
        var request = GetAsync(cache);
        await started.Task;
        if (change == "bulk") cache.ForgetGroups(index, group => group == 0);
        else if (change == "forget") cache.ForgetIndexed(index, 0);
        else cache.ClearIndexed(index, 0);
        resume.SetResult();
        Assert.Equal(2, await request);
        await GetAsync(cache, key: "denied");
        await Assert.ThrowsAsync<InvalidOperationException>(() => GetAsync(cache, key: "failed"));
        Assert.Equal("ada", Assert.Single(index[0]));
        for (var i = 0; i < 30; i++) await GetAsync(cache, key: $"key{i}");
        Assert.InRange(index[0].Count, 1, 10);
        cache.ForgetAll();
        Assert.Empty(index[0]);
    }

    [Fact]
    public async Task A_burst_of_joined_table_changes_visits_each_obsolete_grant_once()
    {
        var index = new Dictionary<int, HashSet<int>> { [0] = [], [1] = [] };
        var cache = new FactCache<int, int>(_time, 10_000, _ => 1,
            (keys, _, _) => Task.FromResult<IReadOnlyDictionary<int, Fact<int>>>(keys.ToDictionary(key => key, _ => new Fact<int>(_truth))),
            (key, add) =>
            {
                var set = index[key < 6400 ? 0 : 1];
                if (add) set.Add(key);
                else set.Remove(key);
            });
        await cache.GetManyAsync(Enumerable.Range(0, 6401).ToArray(), 400, Minute, DataversePurpose.Pages, Token);
        Assert.Equal(6400, index[0].Count);
        _truth = 2;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < 1000; i++) cache.ForgetIndexed(index, 0);
        TestContext.Current.TestOutputHelper!.WriteLine($"1,000 changes to the joined table took {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.00} ms");
        Assert.Empty(index[0]);
        Assert.Equal(1, (await cache.GetAsync(6400, Minute, DataversePurpose.Pages, Token)).Value);
        Assert.Equal(2, (await cache.GetAsync(0, Minute, DataversePurpose.Pages, Token)).Value);
        Assert.Equal(0, Assert.Single(index[0]));
    }

    [Fact]
    public async Task Whole_group_invalidations_release_the_cache_space_before_the_next_fill()
    {
        var index = new Dictionary<char, HashSet<string>>();
        var cache = new FactCache<string, int>(_time, 2, _ => 1,
            (keys, _, _) => Task.FromResult<IReadOnlyDictionary<string, Fact<int>>>(Truth(keys)),
            (key, add) =>
            {
                if (!index.TryGetValue(key[0], out var group)) index[key[0]] = group = [];
                if (add) group.Add(key);
                else if (group.Remove(key) && group.Count == 0) index.Remove(key[0]);
            });
        Assert.Equal(1, await GetAsync(cache, key: "ada"));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await GetAsync(cache, key: "bob"));
        _truth = 2;
        cache.ForgetGroups(index, group => group == 'b');
        Assert.Equal('a', Assert.Single(index.Keys));
        Assert.Equal(2, await GetAsync(cache, key: "ben"));
        Assert.Equal(1, await GetAsync(cache, key: "ada"));
        Assert.Equal(2, await GetAsync(cache, key: "bob"));
    }

    [Fact]
    public async Task A_fact_is_used_until_it_is_as_old_as_the_caller_allows()
    {
        var cache = Cache();
        Assert.Equal(1, await GetAsync(cache));
        _truth = 2;
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await GetAsync(cache));
        Assert.Equal(1, await GetAsync(cache, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, await GetAsync(cache, TimeSpan.FromSeconds(4)));
        // Whoever allows nothing always asks, and the others may use his answer.
        _truth = 3;
        Assert.Equal(3, await GetAsync(cache, TimeSpan.Zero));
        Assert.Equal(3, await GetAsync(cache, TimeSpan.Zero));
        Assert.Equal(3, await GetAsync(cache));
        Assert.Equal(4, _loads.Count);
        _time.Advance(Minute + TimeSpan.FromTicks(1));
        _truth = 4;
        Assert.Equal(4, await GetAsync(cache));
    }

    /// <summary>The answer describes the moment of the question, not the one of its arrival.</summary>
    [Fact]
    public async Task The_age_counts_from_before_the_request()
    {
        var cache = Cache();
        _source = (keys, _) =>
        {
            var facts = Truth(keys);
            _time.Advance(TimeSpan.FromSeconds(15));
            return Task.FromResult(facts);
        };
        await GetAsync(cache);
        _time.Advance(TimeSpan.FromSeconds(45));
        Assert.Equal(1, await GetAsync(cache));
        _time.Advance(TimeSpan.FromSeconds(1));
        _truth = 2;
        Assert.Equal(2, await GetAsync(cache));
    }

    [Fact]
    public async Task Many_callers_share_one_request_also_when_the_first_one_leaves()
    {
        var cache = Cache();
        var gate = new TaskCompletionSource();
        CancellationToken load = default;
        _source = async (keys, token) =>
        {
            load = token;
            await gate.Task.WaitAsync(token);
            return Truth(keys);
        };
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var first = GetAsync(cache, token: leaving.Token);
        var others = Enumerable.Range(0, 99).Select(_ => GetAsync(cache)).ToList();
        await Eventually.TrueAsync(() => _loads.Count == 1);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(load.IsCancellationRequested);
        gate.SetResult();
        Assert.All(await Task.WhenAll(others), value => Assert.Equal(1, value));
        Assert.Single(_loads);
    }

    /// <summary>Dataverse may never answer it, and it may long be back.</summary>
    [Fact]
    public async Task Nobody_joins_a_request_that_has_run_for_longer_than_a_page_waits()
    {
        var cache = Cache();
        var lost = new TaskCompletionSource();
        _source = async (keys, token) =>
        {
            if (_loads.Count == 1) await lost.Task.WaitAsync(token);
            return Truth(keys);
        };
        var first = GetAsync(cache, TimeSpan.FromMinutes(5));
        await Eventually.TrueAsync(() => _loads.Count == 1);
        _time.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(1, await GetAsync(cache, TimeSpan.FromMinutes(5)).WaitAsync(TimeSpan.FromSeconds(10), Token));

        Assert.Equal(2, _loads.Count);
        lost.SetResult();
        await first;
    }

    [Fact]
    public async Task The_request_ends_when_nobody_waits_any_more()
    {
        var cache = Cache();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source = async (keys, token) =>
        {
            var delay = Task.Delay(Timeout.Infinite, token);
            started.SetResult();
            try
            {
                await delay;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A separate token registration could be disposed as this method unwinds before its callback runs.
                ended.SetResult();
                throw;
            }

            return Truth(keys);
        };
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var callers = Enumerable.Range(0, 3).Select(_ => GetAsync(cache, token: leaving.Token)).ToList();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Single(_loads);
        await leaving.CancelAsync();
        foreach (var caller in callers) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        _source = (keys, _) => Task.FromResult(Truth(keys));
        Assert.Equal(1, await GetAsync(cache));
        Assert.Equal(2, _loads.Count);
    }

    [Fact]
    public async Task Failures_and_incomplete_answers_are_never_remembered()
    {
        var cache = Cache();
        await GetAsync(cache);
        _time.Advance(TimeSpan.FromMinutes(2));
        var failures = new Queue<Func<Task<Dictionary<string, Fact<int>>>>>(
        [
            () => throw new PortaqorException(ErrorCode.Unavailable, "away"),
            () => throw new InvalidOperationException("unknown"),
            () => Task.FromException<Dictionary<string, Fact<int>>>(new TaskCanceledException()),
            () => Task.FromResult(new Dictionary<string, Fact<int>> { ["ben"] = new(9) }),
        ]);
        ErrorCode?[] expected = [ErrorCode.Unavailable, null, ErrorCode.Unavailable, ErrorCode.Failed];
        _source = (_, _) => failures.Dequeue()();
        // The old fact is there and too old. It must not come back because the new one is missing.
        foreach (var code in expected) Assert.Equal(code, ((await Record.ExceptionAsync(() => GetAsync(cache))) as PortaqorException)?.Code);
        _truth = 2;
        _source = (keys, _) => Task.FromResult(Truth(keys));
        Assert.Equal(2, await GetAsync(cache));
        Assert.Equal(6, _loads.Count);
    }

    /// <summary>A role is taken away while the old answer is on its way.</summary>
    [Fact]
    public async Task An_answer_from_before_a_change_is_never_used()
    {
        var cache = Cache();
        var arrives = new TaskCompletionSource();
        _source = async (keys, _) =>
        {
            var facts = Truth(keys);
            await arrives.Task;
            return facts;
        };
        var waiting = GetAsync(cache);
        await Eventually.TrueAsync(() => _loads.Count == 1);
        _truth = 2;
        cache.Clear("ada");
        // Whoever comes after the change does not join the old request either.
        var late = GetAsync(cache);
        await Eventually.TrueAsync(() => _loads.Count == 2);
        arrives.SetResult();
        Assert.Equal(2, await late);
        Assert.Equal(2, await waiting);
        Assert.Equal(2, await GetAsync(cache));
    }

    [Fact]
    public async Task Recreating_an_evicted_key_cannot_revive_a_request_from_before_a_clear()
    {
        var cache = Cache(capacity: 10);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source = async (keys, token) =>
        {
            var answer = Truth(keys);
            if (captured.TrySetResult()) await release.Task.WaitAsync(token);
            return answer;
        };
        var old = GetAsync(cache);
        await captured.Task.WaitAsync(Token);
        cache.Clear("ada");
        _truth = 2;
        Assert.Equal(2, await GetAsync(cache));
        _time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 1; i <= 10; i++) await GetAsync(cache, key: $"{i}");
        Assert.DoesNotContain(cache.Active(), item => item.Key == "ada");
        Assert.Equal(2, await GetAsync(cache));
        release.SetResult();
        Assert.Equal(2, await old);
    }

    [Fact]
    public async Task A_failed_batch_never_publishes_a_partial_refresh()
    {
        var cache = Cache();
        await GetAsync(cache);
        await GetAsync(cache, key: "ben");
        _source = (_, _) => Task.FromResult(new Dictionary<string, Fact<int>> { ["ada"] = new(2) });
        await Assert.ThrowsAsync<PortaqorException>(() => cache.RefreshAsync(["ada", "ben"], Token));
        Assert.Equal(1, await GetAsync(cache));
    }

    [Fact]
    public async Task A_failed_first_read_leaves_no_key_to_refresh()
    {
        var cache = Cache();
        _source = (_, _) => throw new PortaqorException(ErrorCode.Unavailable, "Away.");
        await Assert.ThrowsAsync<PortaqorException>(() => GetAsync(cache));
        _source = (keys, _) => Task.FromResult(Truth(keys));
        await cache.RefreshAsync(["ada"], Token);
        Assert.Single(_loads);
    }

    [Fact]
    public async Task Facts_that_change_all_the_time_are_an_outage_and_no_endless_loop()
    {
        var cache = Cache();
        _source = (keys, _) =>
        {
            cache.ClearAll();
            return Task.FromResult(Truth(keys));
        };
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => GetAsync(cache))).Code);
        Assert.Equal(3, _loads.Count);
    }

    [Fact]
    public async Task A_fact_ends_at_the_moment_when_a_grant_starts_or_ends()
    {
        var cache = Cache();
        var end = _time.GetUtcNow().AddSeconds(5);
        _source = (keys, _) => Task.FromResult(keys.ToDictionary(key => key, _ => new Fact<int>(_truth, _truth == 1 ? end : null)));
        await GetAsync(cache);
        _truth = 2;
        _time.Advance(TimeSpan.FromSeconds(4.999));
        Assert.Equal(1, await GetAsync(cache));
        _time.Advance(TimeSpan.FromSeconds(0.001));
        Assert.Equal(2, await GetAsync(cache));
    }

    [Fact]
    public async Task Clearing_concerns_exactly_the_keys_that_are_meant()
    {
        var cache = Cache();
        async Task<string> ReadAsync() => $"{await GetAsync(cache, key: "ada")}{await GetAsync(cache, key: "ben")}{await GetAsync(cache, key: "cleo")}";
        await ReadAsync();
        _truth = 2;
        cache.Clear("ada");
        Assert.Equal("211", await ReadAsync());
        _truth = 3;
        cache.ClearWhere(key => key != "ada");
        Assert.Equal("233", await ReadAsync());
        _truth = 4;
        cache.ClearAll();
        Assert.Equal("444", await ReadAsync());
    }

    /// <summary>Several facts are refreshed with one request, and somebody who asks meanwhile does not wait for it.</summary>
    [Fact]
    public async Task A_refresh_reads_many_facts_with_one_request()
    {
        var cache = Cache();
        await GetAsync(cache, key: "ada");
        await GetAsync(cache, key: "ben");
        _loads.Clear();
        _truth = 2;
        var gate = new TaskCompletionSource();
        _source = async (keys, _) =>
        {
            await gate.Task;
            return Truth(keys);
        };
        var refresh = cache.RefreshAsync(["ada", "ben", "nobody asked for him"], Token);
        Assert.Equal(1, await GetAsync(cache));
        gate.SetResult();
        await refresh;
        Assert.Equal(2, await GetAsync(cache, key: "ben"));
        Assert.Equal(["ada", "ben"], Assert.Single(_loads));
    }

    [Fact]
    public async Task Only_facts_that_somebody_uses_are_kept_fresh_for_the_most_careful_of_them()
    {
        var cache = Cache();
        await GetAsync(cache, TimeSpan.FromSeconds(60), "ada");
        await GetAsync(cache, TimeSpan.FromSeconds(30), "ada");
        await GetAsync(cache, TimeSpan.FromSeconds(60), "ada");
        await GetAsync(cache, TimeSpan.Zero, "ben");
        await GetAsync(cache, TimeSpan.FromSeconds(5), "cleo");
        Assert.Equal([("ada", TimeSpan.FromSeconds(30))], cache.Active());

        _time.Advance(TimeSpan.FromSeconds(20));
        await GetAsync(cache, TimeSpan.FromSeconds(60), "ada");
        Assert.Equal([("ada", TimeSpan.FromSeconds(10))], cache.Active());
        cache.Clear("ada");
        Assert.Equal([("ada", TimeSpan.Zero)], cache.Active());
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty(cache.Active());
    }

    [Fact]
    public async Task The_memory_is_bounded_and_those_who_were_asked_for_last_stay()
    {
        var cache = Cache(capacity: 100);
        for (var i = 0; i < 500; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(1));
            await GetAsync(cache, key: $"{i}");
        }

        _loads.Clear();
        for (var i = 420; i < 500; i++) await GetAsync(cache, key: $"{i}");
        Assert.Empty(_loads);
        await GetAsync(cache, key: "0");
        Assert.Single(_loads);
        Assert.True(cache.Active().Count <= 100);
    }

    [Fact]
    public async Task Several_facts_are_read_together_and_only_those_that_are_missing()
    {
        var cache = Cache();
        await GetAsync(cache, key: "b");
        _loads.Clear();

        Assert.Equal(["a", "b", "c", "d"], (await ManyAsync(cache, 2, "a", "b", "c", "d")).Keys.Order());
        Assert.Equal(["a c", "d"], _loads.Select(keys => string.Join(' ', keys)).Order());
        _loads.Clear();
        await ManyAsync(cache, 2, "a", "b", "c", "d");
        Assert.Empty(_loads);

        _time.Advance(Minute + TimeSpan.FromTicks(1));
        await ManyAsync(cache, 10, "a", "d");
        Assert.Equal(["a", "d"], Assert.Single(_loads));
    }

    [Fact]
    public async Task Several_facts_wait_for_a_request_that_runs_and_ask_for_the_others()
    {
        var answer = new TaskCompletionSource();
        _source = async (keys, _) =>
        {
            await answer.Task;
            return Truth(keys);
        };
        var cache = Cache();
        var first = GetAsync(cache, key: "a");
        var both = ManyAsync(cache, 10, "a", "b");
        await Eventually.TrueAsync(() => Task.FromResult(_loads.Count == 2));
        answer.SetResult();

        Assert.Equal(1, await first);
        Assert.Equal(2, (await both).Count);
        Assert.Equal(["a", "b"], _loads.Select(Assert.Single).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_was_read_before_a_fact_was_forgotten_is_not_used(bool all)
    {
        var cache = Cache();
        await ManyAsync(cache, 10, "a", "b");
        var started = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        _source = async (keys, _) =>
        {
            var facts = Truth(keys);
            started.TrySetResult();
            await answer.Task;
            return facts;
        };
        _time.Advance(Minute + TimeSpan.FromTicks(1));
        var reading = ManyAsync(cache, 10, "a", "b");
        await started.Task;
        _truth = 2;
        if (all) cache.ForgetAll();
        else cache.Forget("a");
        answer.SetResult();

        Assert.Equal([2, all ? 2 : 1], (await reading).OrderBy(fact => fact.Key).Select(fact => fact.Value));
        cache.ForgetAll();
        Assert.Empty(cache.Active());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cached_contact_erased_while_another_is_loading_does_not_return_in_the_batch(bool all)
    {
        var cache = Cache();
        await GetAsync(cache, key: "a");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source = async (keys, _) =>
        {
            var facts = Truth(keys);
            started.TrySetResult();
            await answer.Task;
            return facts;
        };

        var reading = ManyAsync(cache, 10, "a", "b");
        await started.Task;
        _truth = 2;
        if (all) cache.ForgetAll();
        else cache.Forget("a");
        answer.SetResult();

        Assert.Equal([2, all ? 2 : 1], (await reading).OrderBy(fact => fact.Key).Select(fact => fact.Value));
    }

    [Fact]
    public async Task Two_uncached_contact_requests_finishing_in_reverse_order_each_need_one_query()
    {
        var cache = Cache();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source = async (keys, token) =>
        {
            if (started.TrySetResult()) await release.Task.WaitAsync(token);
            return keys.ToDictionary(key => key, _ => new Fact<int>(1, Keep: false));
        };

        var first = ReadAsync();
        await started.Task.WaitAsync(Token);
        Assert.Equal(1, (await ReadAsync())["a"]);
        release.SetResult();
        Assert.Equal(1, (await first)["a"]);
        Assert.Equal(2, _loads.Count);
        Assert.Empty(cache.Active());

        Task<Dictionary<string, int>> ReadAsync() => cache.GetManyAsync(["a"], 1, TimeSpan.Zero, DataversePurpose.Pages, Token);
    }

    [Fact]
    public async Task An_evicted_contact_erased_while_another_is_loading_does_not_return_in_the_batch()
    {
        var cache = Cache(capacity: 1);
        await GetAsync(cache, key: "a");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source = async (keys, token) =>
        {
            var facts = Truth(keys);
            if (started.TrySetResult()) await release.Task.WaitAsync(token);
            return facts;
        };

        var reading = ManyAsync(cache, 10, "a", "b");
        await started.Task.WaitAsync(Token);
        _time.Advance(TimeSpan.FromSeconds(1));
        await GetAsync(cache, key: "c");
        Assert.DoesNotContain(cache.Active(), item => item.Key == "a");
        _truth = 2;
        cache.Forget("a");
        release.SetResult();
        Assert.Equal([2, 1], (await reading).OrderBy(fact => fact.Key).Select(fact => fact.Value));
        Assert.Equal(4, _loads.Count);
    }

    [Fact]
    public async Task A_one_card_budget_keeps_the_newest_contact_after_eviction()
    {
        var cache = Cache(capacity: 1);
        await GetAsync(cache, key: "a");
        _time.Advance(TimeSpan.FromSeconds(1));
        await GetAsync(cache, key: "b");
        await GetAsync(cache, key: "b");
        Assert.Equal(2, _loads.Count);
        Assert.Equal("b", Assert.Single(cache.Active()).Key);
    }

    [Fact]
    public async Task Forgotten_facts_leave_room_for_others()
    {
        var cache = Cache(capacity: 10);
        for (var i = 0; i < 100; i++)
        {
            await GetAsync(cache, key: $"{i}");
            cache.Forget($"{i}");
        }

        string[] keys = [.. Enumerable.Range(200, 10).Select(i => $"{i}")];
        await ManyAsync(cache, 10, keys);
        _loads.Clear();
        await ManyAsync(cache, 10, keys);
        Assert.Empty(_loads);
    }

    private static Task<Dictionary<string, int>> ManyAsync(FactCache<string, int> cache, int most, params string[] keys) =>
        cache.GetManyAsync(keys, most, Minute, DataversePurpose.Pages, Token);

    /// <summary>
    /// Threads read while the truth changes. Whoever starts after a change was announced must never see what was true before it.
    /// </summary>
    [Fact]
    public async Task Nobody_sees_an_old_fact_after_a_change_was_announced()
    {
        var announced = 1;
        var cache = new FactCache<string, int>(TimeProvider.System, 1000, _ => 1, async (keys, _, _) =>
        {
            var facts = Truth(keys);
            await Task.Yield();
            return facts;
        });
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var stale = 0;
        var reads = 0;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                var least = Volatile.Read(ref announced);
                try
                {
                    if (await GetAsync(cache) < least) Interlocked.Increment(ref stale);
                    Interlocked.Increment(ref reads);
                }
                catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
                {
                    // It changed three times while it was read.
                }
            }
        }, Token)).ToList();
        while (!end.IsCancellationRequested)
        {
            var next = Interlocked.Increment(ref _truth);
            if (next % 3 == 0) cache.ClearAll();
            else cache.Clear("ada");
            Volatile.Write(ref announced, next);
            if (next % 50 == 0) await Task.Yield();
        }

        await Task.WhenAll(readers);
        Assert.Equal(0, stale);
        Assert.True(reads > 1000, $"Only {reads} reads.");
    }
}
