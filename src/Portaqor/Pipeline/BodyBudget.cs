using System.Buffers;

namespace Portaqor.Pipeline;

/// <summary>
/// How many bytes of request bodies are held in memory at once. Only bytes that have arrived count, so an announced length costs nothing.
/// Whoever cannot be checked before the body is read gets a part of the budget only, together and for each address. And such a body has its
/// room only while nobody else needs it. When a limit is reached, the unproven bodies in it are given up in this order: first those of a network
/// that holds more than one body of the largest size, from the network that holds the most; then whoever has sent nothing for the longest time.
/// So one delivery on its way is not given up while few addresses hold the room, however fast they send, and a body that keeps coming fits
/// however many others stand still. Many addresses that each hold little and keep sending, or one address that all senders share, can still push
/// out a slow one. Singleton, safe for concurrent use.
/// </summary>
internal sealed class BodyBudget(long most)
{
    private const int FirstBuffer = 4096;

    private readonly Lock _lock = new();
    private readonly Dictionary<object, long> _held = [];

    /// <summary>Bodies of unproven senders that are still being read, the one that has sent nothing for the longest time first.</summary>
    private readonly LinkedList<Share> _waiting = new();

    private long _used;
    private long _unproven;

    /// <summary>One body. Dispose it when the body is no longer held.</summary>
    /// <param name="holder">Who else counts with this body, such as one contact or one signing caller. Null for no such limit.</param>
    /// <param name="shares">Into how many parts the budget is divided for one holder.</param>
    /// <param name="stranger">
    /// The network of a sender that nothing has proven yet, as <see cref="PublicCalls.Network"/> names it. Null for a proven one.
    /// </param>
    /// <param name="largest">Largest body of the route. One body of this size always fits when nothing else is held.</param>
    public Share Open(object? holder, int shares, string? stranger, int largest) => new(this, holder, shares, stranger, largest + 1L);

    private bool TryAdd(Share share, int bytes)
    {
        List<Share>? dropped = null;
        bool fits;
        lock (_lock)
        {
            while (true)
            {
                var counts = Exceeded(share, bytes);
                fits = counts is null && !share.IsDropped;
                if (counts is null || share.IsDropped) break;
                if (Victim(share, counts) is not { } victim) break;
                Remove(victim);
                victim.IsDropped = true;
                (dropped ??= []).Add(victim);
            }

            if (fits)
            {
                Add(share, bytes);
                if (share.Stranger is not null)
                {
                    if (share.Place.List is not null) _waiting.Remove(share.Place);
                    _waiting.AddLast(share.Place);
                }
            }
        }

        // Not under the lock: the reads that end here run on at once.
        foreach (var other in dropped ?? []) other.End();
        return fits;
    }

    /// <summary>Which body gives up its room for <paramref name="share"/>, in the order that the class describes. Null when none counts.</summary>
    private Share? Victim(Share share, Func<Share, bool> counts)
    {
        Share? victim = null;
        long most = 0;
        // The one without progress longest comes first, so it wins among equals.
        foreach (var other in _waiting)
        {
            if (other == share || !counts(other)) continue;
            var held = Of((typeof(Share), other.Stranger!));
            // Up to one largest body is what a single delivery needs, and does not make a network one that holds much.
            if (held < other.Least) held = 0;
            if (victim is null || held > most) (victim, most) = (other, held);
        }

        return victim;
    }

    /// <summary>The first limit that the bytes would pass, as the test for the bodies that count in it. Null when they fit.</summary>
    private Func<Share, bool>? Exceeded(Share share, int bytes)
    {
        if (_used + bytes > most) return static _ => true;
        if (share.Holder is { } holder && Of(holder) + bytes > Math.Max(most / share.Shares, share.Least)) return other => holder.Equals(other.Holder);
        if (share.Stranger is not { } stranger) return null;
        // Half for all of them, and a sixteenth for one address, whatever it asks for.
        if (_unproven + bytes > Math.Max(most / 2, share.Least)) return static _ => true;
        return Of((typeof(Share), stranger)) + bytes > Math.Max(most / 16, share.Least) ? other => other.Stranger == stranger : null;
    }

    private void Add(Share share, long bytes)
    {
        _used += bytes;
        share.Bytes += bytes;
        if (share.Holder is { } holder) Change(holder, bytes);
        if (share.Stranger is not { } stranger) return;
        _unproven += bytes;
        Change((typeof(Share), stranger), bytes);
    }

    /// <summary>Whether all senders together have no room, and not only this one.</summary>
    private bool IsFull(int bytes)
    {
        lock (_lock) return _used + bytes > most || _unproven + bytes > most / 2;
    }

    private long Of(object key) => _held.GetValueOrDefault(key);

    private void Change(object key, long bytes)
    {
        var now = Of(key) + bytes;
        if (now == 0) _held.Remove(key);
        else _held[key] = now;
    }

    /// <returns>False when it was given up meanwhile.</returns>
    private bool Complete(Share share)
    {
        lock (_lock)
        {
            if (share.Place.List is not null) _waiting.Remove(share.Place);
            return !share.IsDropped;
        }
    }

    private void Release(Share share)
    {
        lock (_lock) Remove(share);
    }

    private void Remove(Share share)
    {
        if (share.Place.List is not null) _waiting.Remove(share.Place);
        Add(share, -share.Bytes);
    }

    /// <summary>What one body takes of the budget.</summary>
    internal sealed class Share : IDisposable
    {
        private readonly BodyBudget _budget;
        private readonly CancellationTokenSource? _dropped;

        public Share(BodyBudget budget, object? holder, int shares, string? stranger, long least)
        {
            (_budget, Holder, Shares, Stranger, Least) = (budget, holder, shares, stranger, least);
            Place = new LinkedListNode<Share>(this);
            // Only an unproven body is ever given up. Without a timer there is nothing to dispose.
            if (stranger is not null) _dropped = new CancellationTokenSource();
        }

        public object? Holder { get; }

        public int Shares { get; }

        public string? Stranger { get; }

        public long Least { get; }

        public long Bytes { get; set; }

        /// <summary>Its room went to somebody else before the body was complete.</summary>
        public bool IsDropped { get; set; }

        public LinkedListNode<Share> Place { get; }

        public void End() => _dropped!.Cancel();

        /// <summary>
        /// Reads a body into a rented buffer that grows with what arrives. The caller returns it to <see cref="ArrayPool{T}.Shared"/>, and the
        /// bytes count until this share is disposed.
        /// </summary>
        /// <param name="source">The body.</param>
        /// <param name="limit">Most bytes that are taken.</param>
        /// <param name="tooLarge">What to throw when more arrive.</param>
        /// <param name="noRoom">What to throw when the budget is used up. True: all of it, false: the part of this sender.</param>
        /// <param name="givenUp">What to throw when the room of this body went to others.</param>
        /// <param name="cancellationToken">The deadline of the read, and the end of the request.</param>
        public async Task<(byte[] Buffer, int Length)> ReadAsync(
            Stream source, int limit, Func<Exception> tooLarge, Func<bool, Exception> noRoom, Func<Exception> givenUp, CancellationToken cancellationToken)
        {
            using var either = _dropped is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _dropped.Token);
            var end = either?.Token ?? cancellationToken;
            // One byte more than allowed, so that the end is seen without another buffer.
            var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(FirstBuffer, limit + 1L));
            var filled = 0;
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(filled), end);
                    if (read == 0) return _budget.Complete(this) ? (buffer, filled) : throw givenUp();
                    filled += read;
                    if (filled > limit) throw tooLarge();
                    if (!_budget.TryAdd(this, read)) throw IsDropped ? givenUp() : noRoom(_budget.IsFull(read));
                    if (filled < buffer.Length) continue;
                    var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(buffer.Length * 2L, limit + 1L));
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
            }
            catch (OperationCanceledException) when (IsDropped && !cancellationToken.IsCancellationRequested)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw givenUp();
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buffer);
                throw;
            }
        }

        public void Dispose() => _budget.Release(this);
    }
}
