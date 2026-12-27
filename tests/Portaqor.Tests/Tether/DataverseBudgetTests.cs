using Microsoft.Extensions.Time.Testing;
using Portaqor.Tether;
using Portaqor.TestKit;

namespace Portaqor.Tests.Tether;

/// <summary>Places, turns and pauses without any request.</summary>
public sealed class DataverseBudgetTests : IDisposable
{
    private static readonly DataverseLane Customers = new("customers", false, false);
    private static readonly DataverseLane Partners = new("partners", false, false);
    private static readonly DataverseLane Visitors = new("customers", true, false);
    private static readonly DataverseLane Jobs = new("customers", false, true);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>For a result that must be there, so that a broken rule fails a test and does not hang it.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new();
    private readonly DataverseBudget _budget;

    public DataverseBudgetTests() => _budget = new DataverseBudget(_time, 25);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _budget.Dispose();

    private Task<DataverseBudget.Place> EnterAsync(DataverseLane lane, TimeSpan? patience = null, CancellationToken? token = null) => _budget.EnterAsync(lane, patience ?? Patience, token ?? Token).AsTask();

    private static async Task<PortaqorException> RefusedAsync(Task task)
    {
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => task);
        Assert.Equal(ErrorCode.Unavailable, refused.Code);
        return refused;
    }

    [Fact]
    public async Task Waiting_lanes_are_served_in_turn()
    {
        _budget.Recommend(1);
        var place = await EnterAsync(Customers);
        var order = new List<string>();
        var tasks = new List<Task>();
        foreach (var lane in new[] { Customers, Customers, Customers, Partners, Partners, Visitors })
        {
            tasks.Add(EnterAsync(lane).ContinueWith(
                entered =>
                {
                    order.Add(lane == Visitors ? "visitors" : lane.Site!);
                    entered.Result.Dispose();
                },
                Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        }

        place.Dispose();
        await Task.WhenAll(tasks);

        Assert.Equal(["customers", "partners", "visitors", "customers", "partners", "customers"], order);
        Assert.Equal((0, 0), (_budget.State.Running, _budget.State.Waiting));
    }

    /// <summary>Instances share the application user, so together they can be too many although each keeps to the recommended number.</summary>
    [Fact]
    public async Task After_too_many_requests_at_once_half_as_many_are_sent_and_the_number_grows_back()
    {
        _budget.Recommend(8);
        // Both refusals of one burst.
        for (var refusal = 0; refusal < 2; refusal++)
        {
            _budget.PauseFor(TimeSpan.FromSeconds(1), narrow: true);
        }

        _time.Advance(TimeSpan.FromSeconds(1));
        var places = new List<DataverseBudget.Place>();
        for (var i = 0; i < 4; i++) places.Add(await EnterAsync(Customers));
        var fifth = EnterAsync(Customers, TimeSpan.FromMinutes(1));
        Assert.Equal((4, 4, 1), (_budget.State.Running, _budget.State.Limit, _budget.State.Waiting));

        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(6, _budget.State.Limit);
        places[0].Dispose();
        places.Add(await fifth);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(8, _budget.State.Limit);
        foreach (var place in places.Skip(1)) place.Dispose();
    }

    [Fact]
    public async Task Widening_serves_waiting_lanes_even_when_no_request_finishes()
    {
        _budget.Recommend(4);
        _budget.PauseFor(TimeSpan.FromSeconds(1), narrow: true);
        _time.Advance(TimeSpan.FromSeconds(1));
        using var first = await EnterAsync(Customers);
        using var second = await EnterAsync(Customers);
        var third = EnterAsync(Partners);
        var fourth = EnterAsync(Customers);

        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal((3, 1), (_budget.State.Running, _budget.State.Waiting));
        using var next = await third.WaitAsync(Soon, Token);
        _time.Advance(TimeSpan.FromSeconds(5));
        using var last = await fourth.WaitAsync(Soon, Token);
        Assert.Equal((4, 0), (_budget.State.Running, _budget.State.Waiting));
    }

    [Fact]
    public async Task Whoever_gives_up_leaves_no_trace()
    {
        _budget.Recommend(1);
        var place = await EnterAsync(Customers);
        using var cancel = new CancellationTokenSource();
        var cancelled = EnterAsync(Customers, token: cancel.Token);
        var late = EnterAsync(Partners);
        var patient = EnterAsync(Partners, TimeSpan.FromMinutes(5));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        // No pause was announced, so a page waits a little longer than its patience for one.
        _time.Advance(TimeSpan.FromSeconds(36));
        await RefusedAsync(late);
        Assert.Equal(1, _budget.State.Waiting);

        place.Dispose();
        (await patient).Dispose();
        Assert.Equal((0, 4, 0), (_budget.State.Running, _budget.State.Limit + 3, _budget.State.Waiting));
        (await EnterAsync(Customers)).Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EnterAsync(Customers, token: cancel.Token));
    }

    [Fact]
    public async Task A_pause_counts_for_everybody_and_impatient_ones_hear_it_at_once()
    {
        _budget.Recommend(1);
        var place = await EnterAsync(Customers);
        Assert.False(_budget.HasQueue(Customers));
        var page = EnterAsync(Customers);
        Assert.True(_budget.HasQueue(Customers));
        Assert.False(_budget.HasQueue(Jobs));
        var job = EnterAsync(Jobs, TimeSpan.FromMinutes(5));

        _budget.PauseFor(TimeSpan.FromMinutes(1));
        Assert.False(_budget.HasQueue(Jobs));
        // A shorter one does not end the longer one.
        _budget.PauseFor(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromMinutes(1), (await RefusedAsync(page)).RetryAfter);
        Assert.Equal(TimeSpan.FromMinutes(1), (await RefusedAsync(EnterAsync(Partners))).RetryAfter);
        place.Dispose();
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(job.IsCompleted);
        Assert.Equal(TimeSpan.FromSeconds(1), _budget.State.Pause);
        // Short enough to wait for, and behind the job.
        var next = EnterAsync(Customers);
        Assert.False(next.IsCompleted);

        _time.Advance(TimeSpan.FromSeconds(1));
        (await job).Dispose();
        (await next).Dispose();
    }

    [Fact]
    public async Task Shares_never_reach_zero_and_leave_room_for_others()
    {
        _budget.Recommend(1);
        // A quarter of one is still one.
        (await EnterAsync(Visitors)).Dispose();
        _budget.Recommend(8);
        var places = new[] { await EnterAsync(Visitors), await EnterAsync(Visitors) };
        var visitor = EnterAsync(Visitors);
        Assert.False(visitor.IsCompleted);
        var jobs = new List<DataverseBudget.Place>();
        for (var i = 0; i < 5; i++) jobs.Add(await EnterAsync(Jobs));
        foreach (var job in jobs) job.Dispose();

        // One user for both purposes: jobs get half.
        _budget.IsShared = true;
        jobs.Clear();
        for (var i = 0; i < 4; i++) jobs.Add(await EnterAsync(Jobs));
        var waiting = EnterAsync(Jobs);
        Assert.False(waiting.IsCompleted);
        (await EnterAsync(Customers)).Dispose();

        places[0].Dispose();
        (await visitor).Dispose();
        jobs[0].Dispose();
        (await waiting).Dispose();
    }

    [Fact]
    public async Task A_full_lane_is_refused_and_others_still_wait()
    {
        _budget.Recommend(1);
        var place = await EnterAsync(Customers);
        var waiting = Enumerable.Range(0, 1000).Select(_ => PassAsync(Customers)).ToList();

        Assert.False(_budget.HasQueue(Customers));
        await RefusedAsync(EnterAsync(Customers));
        waiting.Add(PassAsync(Partners));
        Assert.True(_budget.HasQueue(Partners));
        Assert.Equal(1001, _budget.State.Waiting);

        place.Dispose();
        await Task.WhenAll(waiting);

        async Task PassAsync(DataverseLane lane) => (await EnterAsync(lane)).Dispose();
    }

    /// <summary>When more arrives than Dataverse takes, a new page call hears it at once instead of waiting with all the others.</summary>
    [Fact]
    public async Task A_lane_that_waits_without_a_break_refuses_new_page_calls_early()
    {
        _budget.Recommend(1);
        var place = await EnterAsync(Customers);
        // A burst: it is served however long the single wait takes, up to a second.
        var burst = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.False(burst.IsCompleted);
        var underWay = EnterAsync(Customers);
        var job = EnterAsync(Jobs, TimeSpan.FromMinutes(5));

        _time.Advance(TimeSpan.FromMilliseconds(100));
        var late = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        var other = _budget.EnterAsync(Partners, Patience, Token, mayBeRefused: true).AsTask();
        var later = EnterAsync(Customers);
        _time.Advance(TimeSpan.FromMilliseconds(25));
        var refused = await RefusedAsync(late.WaitAsync(Soon, Token));
        Assert.Equal(TimeSpan.FromSeconds(1), refused.RetryAfter);
        // Whoever waited before, a call that is under way, a job and another site go on waiting.
        Assert.All(new Task[] { burst, underWay, later, job, other }, task => Assert.False(task.IsCompleted));

        place.Dispose();
        foreach (var next in new[] { burst, job, other, underWay, later }) (await next.WaitAsync(Soon, Token)).Dispose();
        Assert.Equal((0, 0), (_budget.State.Running, _budget.State.Waiting));

        // The lane has just refused, so its next wait is short too.
        place = await EnterAsync(Customers);
        var again = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromMilliseconds(25));
        await RefusedAsync(again.WaitAsync(Soon, Token));
        // A second without a refusal ends that.
        _time.Advance(TimeSpan.FromSeconds(1));
        var after = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.False(after.IsCompleted);
        place.Dispose();
        (await after.WaitAsync(Soon, Token)).Dispose();
        place = await EnterAsync(Customers);
        place.Dispose();
    }

    /// <summary>A pause that Dataverse asked for is waited out as before: it is no overload.</summary>
    [Fact]
    public async Task A_wait_for_the_end_of_a_pause_refuses_nobody()
    {
        _budget.Recommend(1);
        _budget.PauseFor(TimeSpan.FromSeconds(4));
        var first = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromSeconds(3));
        var second = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromSeconds(1));
        (await first.WaitAsync(Soon, Token)).Dispose();
        (await second.WaitAsync(Soon, Token)).Dispose();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(20, 20)]
    [InlineData(52, 52)]
    [InlineData(1000, 52)]
    public void The_recommended_number_has_sane_limits(int recommended, int limit)
    {
        Assert.Equal(4, _budget.State.Limit);
        _budget.Recommend(recommended);
        Assert.Equal(limit, _budget.State.Limit);
    }

    [Fact]
    public async Task Under_load_the_limit_holds_and_nothing_is_lost()
    {
        using var budget = new DataverseBudget(TimeProvider.System, 25);
        budget.Recommend(6);
        var (running, highest, done) = (0, 0, 0);
        await Parallel.ForAsync(0, 5000, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = Token }, async (i, token) =>
        {
            var lane = (i % 4) switch { 0 => Customers, 1 => Partners, 2 => Visitors, _ => Jobs };
            if (i % 500 == 0) budget.PauseFor(TimeSpan.FromMilliseconds(5));
            using var cancel = new CancellationTokenSource();
            var entering = budget.EnterAsync(lane, Patience, cancel.Token);
            if (i % 10 == 0) await cancel.CancelAsync();
            try
            {
                using var place = await entering;
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref highest, now);
                await Task.Yield();
                Interlocked.Decrement(ref running);
                Interlocked.Increment(ref done);
            }
            catch (OperationCanceledException)
            {
            }
        });

        Assert.InRange(highest, 2, 6);
        Assert.InRange(done, 4500, 5000);
        Assert.Equal((0, 0), (budget.State.Running, budget.State.Waiting));

        static void InterlockedMax(ref int target, int value)
        {
            for (var seen = Volatile.Read(ref target); value > seen;)
            {
                var before = Interlocked.CompareExchange(ref target, value, seen);
                if (before == seen) return;
                seen = before;
            }
        }
    }

    [Fact]
    public async Task After_an_overload_a_burst_that_waits_a_moment_is_not_refused()
    {
        _budget.Recommend(1);
        await OverloadAsync();

        // Short bursts from now on, each soon after the last: one call runs, the next waits a moment and no queue stands.
        for (var burst = 0; burst < 6; burst++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(600));
            var first = await EnterAsync(Customers);
            var next = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
            _time.Advance(TimeSpan.FromMilliseconds(100));
            first.Dispose();
            (await next.WaitAsync(Soon, Token)).Dispose();
        }
    }

    /// <summary>Early refusals empty the queue again and again while Dataverse stays overloaded. Each new call still hears it early.</summary>
    [Fact]
    public async Task While_calls_keep_coming_to_a_full_lane_a_queue_that_empties_does_not_end_the_refusing()
    {
        _budget.Recommend(1);
        await OverloadAsync();
        var place = await EnterAsync(Customers);

        for (var call = 0; call < 60; call++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(20));
            var refused = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
            _time.Advance(TimeSpan.FromMilliseconds(30));
            await RefusedAsync(refused.WaitAsync(Soon, Token));
        }

        place.Dispose();
    }

    /// <summary>A queue that stood for a second, one early refusal, and then an empty lane.</summary>
    private async Task OverloadAsync()
    {
        var place = await EnterAsync(Customers);
        var queued = EnterAsync(Customers);
        _time.Advance(TimeSpan.FromSeconds(1));
        var refused = _budget.EnterAsync(Customers, Patience, Token, mayBeRefused: true).AsTask();
        _time.Advance(TimeSpan.FromMilliseconds(30));
        await RefusedAsync(refused.WaitAsync(Soon, Token));
        place.Dispose();
        (await queued.WaitAsync(Soon, Token)).Dispose();
    }

    [Fact]
    public async Task A_request_that_comes_just_before_the_end_of_a_pause_is_served_when_the_timer_fired_early()
    {
        var early = new EarlyTimers(_time);
        using var budget = new DataverseBudget(early, 25);
        budget.PauseFor(TimeSpan.FromSeconds(30));
        // The timer fires now, and nobody waits.
        _time.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(2));
        var waiting = budget.EnterAsync(Customers, Patience, Token).AsTask();

        _time.Advance(TimeSpan.FromSeconds(3));

        (await waiting.WaitAsync(Soon, Token)).Dispose();
    }

    /// <summary>Timers that fire 4 ms early, as they can on Linux.</summary>
    private sealed class EarlyTimers(FakeTimeProvider clock) : TimeProvider
    {
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Shortened(clock.CreateTimer(callback, state, Cut(dueTime), period));

        private static TimeSpan Cut(TimeSpan due) => due > TimeSpan.FromMilliseconds(4) ? due - TimeSpan.FromMilliseconds(4) : due;

        private sealed class Shortened(ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(Cut(dueTime), period);

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
