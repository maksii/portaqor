using System.Diagnostics.CodeAnalysis;

namespace Portaqor.Tether;

/// <summary>Which share of a budget a request belongs to.</summary>
/// <param name="Site">Name of the site. Null for questions of Portaqor itself.</param>
/// <param name="IsPublic">Caused by a visitor whom nobody knows.</param>
/// <param name="IsJob">Work that nobody waits for.</param>
/// <param name="IsStaff">Who may open the staff page. Few and small, and needed most while everything else waits.</param>
internal readonly record struct DataverseLane(string? Site, bool IsPublic, bool IsJob, bool IsStaff = false);

/// <summary>
/// The parallel requests of one application user, at most as many as Dataverse recommends. Waiting requests are taken from the lanes in turn, so one
/// busy site cannot block another. After a throttled request nobody sends until the time that Dataverse named. When a lane gets more than
/// Dataverse takes, new page calls of it are refused early. Safe for concurrent use.
/// </summary>
internal sealed class DataverseBudget(TimeProvider time, int publicPercent) : IDisposable
{
    /// <summary>Until Dataverse has recommended a number with its first answer.</summary>
    private const int FirstLimit = 4;

    /// <summary>The service refuses more parallel requests of one user.</summary>
    private const int HighestLimit = 52;

    private const int LongestQueue = 1000;

    /// <summary>Places beside the recommended number that only questions about staff get. A start reads the metadata of many tables at once.</summary>
    private const int StaffPlaces = 2;

    /// <summary>After a narrowing one request more at a time for each such time without another one.</summary>
    private static readonly TimeSpan Widening = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A lane is overloaded when requests of it have waited without a break for this long, or one was refused for that less long ago. A burst,
    /// such as all calls of a page that loads, is over sooner.
    /// </summary>
    private static readonly TimeSpan Standing = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What a call that may be refused still waits in an overloaded lane, so that the calls that are accepted take little longer than without
    /// overload.
    /// </summary>
    private static readonly TimeSpan OverloadWait = TimeSpan.FromMilliseconds(25);

    /// <summary>So long without a request that had to wait, and the lane is not overloaded any more.</summary>
    private static readonly TimeSpan Calm = TimeSpan.FromMilliseconds(100);

    private readonly Lock _lock = new();

    /// <summary>One for each lane that ever had to wait: a few for each site.</summary>
    private readonly Dictionary<DataverseLane, Queue> _queues = [];

    /// <summary>Lanes with waiting requests. The first one is served next and then goes to the end.</summary>
    private readonly LinkedList<DataverseLane> _turns = [];

    private readonly long _start = time.GetTimestamp();
    private int _limit = FirstLimit;
    private int _narrowed = HighestLimit;
    private TimeSpan _narrowedAt;
    private int _running;
    private int _runningPublic;
    private int _runningJobs;
    private int _waiting;
    private TimeSpan _pausedUntil;
    private ITimer? _wake;

    private sealed class Waiter(TimeSpan patience) : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public TimeSpan Patience { get; } = patience;
    }

    private sealed class Queue
    {
        public LinkedList<Waiter> Waiting { get; } = [];

        /// <summary>Since when somebody waits without a break.</summary>
        public TimeSpan Since { get; set; }

        /// <summary>When a request last found no free place.</summary>
        public TimeSpan Waited { get; set; }

        /// <summary>When the last request was refused because of overload.</summary>
        public TimeSpan? Refused { get; set; }
    }

    /// <summary>
    /// Pages and jobs use the same application user. Jobs then get at most half of the parallel requests, so pages always find room.
    /// </summary>
    public bool IsShared { get; set; }

    /// <summary>Requests that Dataverse will still accept in its window of five minutes, as it said last.</summary>
    public long? RemainingRequests { get; set; }

    public (int Running, int Limit, int Waiting, TimeSpan Pause) State
    {
        get
        {
            lock (_lock) return (_running, Current, _waiting, Pause);
        }
    }

    /// <summary>A hint for combining reads. Every request still enters the budget normally.</summary>
    public bool HasQueue(DataverseLane lane)
    {
        if (Volatile.Read(ref _waiting) == 0) return false;
        lock (_lock) return _queues.TryGetValue(lane, out var queue) && queue.Waiting.Count is > 0 and < LongestQueue && Pause == TimeSpan.Zero;
    }

    private TimeSpan Pause => _pausedUntil - time.GetElapsedTime(_start) is { Ticks: > 0 } rest ? rest : TimeSpan.Zero;

    /// <summary>
    /// Waits for a place. Dispose the result after the answer was read. Throws <see cref="ErrorCode.Unavailable"/> when a pause is longer than
    /// <paramref name="patience"/>, when the lane is full, or when no place became free in time.
    /// </summary>
    /// <param name="lane">Whose share the request belongs to.</param>
    /// <param name="patience">The longest pause that is waited for.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <param name="mayBeRefused">
    /// For the first request of a page call: in an overloaded lane it waits only a moment, so that the page hears it early and calls that are
    /// under way get their places.
    /// </param>
    public async ValueTask<Place> EnterAsync(DataverseLane lane, TimeSpan patience, CancellationToken cancellationToken, bool mayBeRefused = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Queue? queue;
        Waiter waiter;
        LinkedListNode<Waiter> node;
        bool isOverload;
        lock (_lock)
        {
            if (Pause > patience) throw Paused(Pause);
            if (!_queues.TryGetValue(lane, out queue)) _queues[lane] = queue = new Queue();
            var waiting = queue.Waiting;
            if (waiting.Count == 0 && Pause == TimeSpan.Zero && HasRoom(lane))
            {
                Count(lane, 1);
                return new Place(this, lane);
            }

            if (waiting.Count >= LongestQueue) throw new PortaqorException(ErrorCode.Unavailable, "Too many requests wait for Dataverse.") { RetryAfter = TimeSpan.FromSeconds(5) };
            var now = time.GetElapsedTime(_start);
            if (waiting.Count == 0) queue.Since = now;
            // Waiting for the end of a pause that Dataverse asked for is no overload, so the second counts from its end.
            // An overloaded lane is asked for places all the time, also while early refusals keep its queue empty. A gap ends the memory: without
            // this, each refusal would renew it, and short bursts far below the capacity would be refused for ever.
            if (now - queue.Waited >= Calm) queue.Refused = null;
            queue.Waited = now;
            isOverload = mayBeRefused && Pause == TimeSpan.Zero
                && (now - (queue.Since > _pausedUntil ? queue.Since : _pausedUntil) >= Standing || now - queue.Refused < Standing);
            waiter = new Waiter(patience);
            node = waiting.AddLast(waiter);
            if (waiting.Count == 1) _turns.AddLast(lane);
            if (++_waiting == 1) WakeOnWidening();
        }

        // A wait can be longer than a pause that somebody accepts, because places become free one by one.
        using var limit = new CancellationTokenSource(isOverload ? OverloadWait : patience + TimeSpan.FromSeconds(30), time);
        await using (cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).TrySetCanceled(token), waiter))
        await using (limit.Token.UnsafeRegister(
            isOverload
                ? static state => ((Waiter)state!).TrySetException(
                    new PortaqorException(ErrorCode.Unavailable, "Dataverse has more requests than it can take.") { RetryAfter = TimeSpan.FromSeconds(1) })
                : static state => ((Waiter)state!).TrySetException(
                    new PortaqorException(ErrorCode.Unavailable, "No request to Dataverse became free in time.") { RetryAfter = TimeSpan.FromSeconds(5) }),
            waiter))
        {
            try
            {
                await waiter.Task;
                return new Place(this, lane);
            }
            catch
            {
                lock (_lock)
                {
                    if (isOverload && limit.IsCancellationRequested) queue.Refused = time.GetElapsedTime(_start);
                    Forget(lane, node);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Pause every request of this application user. When too many ran concurrently, halve the limit once for the whole burst.
    /// </summary>
    public void PauseFor(TimeSpan pause, bool narrow = false)
    {
        lock (_lock)
        {
            if (narrow && Pause == TimeSpan.Zero)
            {
                _narrowed = Math.Max(1, Current / 2);
                _narrowedAt = time.GetElapsedTime(_start);
            }

            var until = time.GetElapsedTime(_start) + pause;
            if (until <= _pausedUntil) return;
            _pausedUntil = until;
            WakeAfter(pause);
            // Whoever cannot wait that long hears it now and not after a time limit.
            foreach (var waiter in _queues.Values.SelectMany(queue => queue.Waiting).Where(waiter => waiter.Patience < pause)) waiter.TrySetException(Paused(pause));
        }
    }

    private void WakeAfter(TimeSpan delay)
    {
        _wake ??= time.CreateTimer(static state => ((DataverseBudget)state!).Serve(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _wake.Change(delay, Timeout.InfiniteTimeSpan);
    }

    // A long-running request may still be busy when the next place becomes available.
    private void WakeOnWidening()
    {
        if (_waiting == 0 || _narrowed >= _limit || Pause > TimeSpan.Zero) return;
        var elapsed = (time.GetElapsedTime(_start) - _narrowedAt).Ticks;
        if (_narrowed + (elapsed / Widening.Ticks) < _limit) WakeAfter(TimeSpan.FromTicks(Widening.Ticks - (elapsed % Widening.Ticks)));
    }

    /// <summary>The number of parallel requests that an answer recommended.</summary>
    public void Recommend(int parallel)
    {
        parallel = Math.Clamp(parallel, 1, HighestLimit);
        if (parallel == Volatile.Read(ref _limit)) return;
        lock (_lock) _limit = parallel;
        Serve();
    }

    public void Dispose() => _wake?.Dispose();

    [SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types", Justification = "Never compared.")]
    internal readonly struct Place(DataverseBudget budget, DataverseLane lane) : IDisposable
    {
        public void Dispose() => budget.Serve(lane);
    }

    private static PortaqorException Paused(TimeSpan pause) => new(ErrorCode.Unavailable, "Dataverse asked for a pause.") { RetryAfter = pause };

    private void Count(DataverseLane lane, int change)
    {
        _running += change;
        if (lane.IsPublic) _runningPublic += change;
        if (lane.IsJob) _runningJobs += change;
    }

    /// <summary>Requests at once: the recommended number, or less after a refusal for concurrency.</summary>
    private int Current => (int)Math.Min(_limit, _narrowed + ((time.GetElapsedTime(_start) - _narrowedAt).Ticks / Widening.Ticks));

    private int Most(DataverseLane lane) => lane.IsStaff ? Math.Max(Current, Math.Min(Current + StaffPlaces, HighestLimit)) : Current;

    private bool HasRoom(DataverseLane lane) =>
        _running < Most(lane)
        && (!lane.IsPublic || _runningPublic < Math.Max(1, Current * publicPercent / 100))
        && (!lane.IsJob || !IsShared || _runningJobs < Math.Max(1, Current / 2));

    /// <summary>Gives free places to waiting requests, one lane after the other.</summary>
    private void Serve(DataverseLane? released = null)
    {
        lock (_lock)
        {
            // A new arrival cannot take the released place ahead of an already waiting lane.
            if (released is { } finished) Count(finished, -1);
            if (Pause is { Ticks: > 0 } rest)
            {
                // A timer can fire a little early. It is set again also when nobody waits yet: somebody can come before the pause is over.
                WakeAfter(rest);
                return;
            }

            if (_waiting == 0) return;

            for (var turn = _turns.First; turn is not null && _running < Current + StaffPlaces;)
            {
                var lane = turn.Value;
                if (!HasRoom(lane))
                {
                    turn = turn.Next;
                    continue;
                }

                var node = _queues[lane].Waiting.First!;
                var next = turn.Next;
                _turns.Remove(turn);
                _turns.AddLast(turn);
                Forget(lane, node);
                if (node.Value.TrySetResult()) Count(lane, 1);
                turn = next ?? _turns.First;
            }

            WakeOnWidening();
        }
    }

    private void Forget(DataverseLane lane, LinkedListNode<Waiter> node)
    {
        // Served or given up meanwhile.
        if (node.List is not { } waiting) return;
        waiting.Remove(node);
        _waiting--;
        if (waiting.Count == 0) _turns.Remove(lane);
    }
}
