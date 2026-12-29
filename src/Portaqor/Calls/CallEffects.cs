namespace Portaqor.Calls;

/// <summary>
/// Remembers whether the call may have changed something outside the database. A failed call frees its request key only when
/// it cannot have. Safe for concurrent use.
/// </summary>
internal sealed class CallEffects(bool readOnly)
{
    private readonly AsyncLocal<EffectWatch?> _watch = new();
    private int _started;
    private int _refused;

    /// <summary>
    /// A request of the call got a place in the budget of Dataverse. Its later requests are not refused for overload, so that work under way
    /// ends. Shared with the checks of the call.
    /// </summary>
    public bool HasReachedDataverse { get; set; }

    /// <summary>
    /// True after the first write. It becomes false again when that write was the only one and was definitely refused.
    /// </summary>
    public bool Possible
    {
        get
        {
            // Read in this order: a write that starts in between makes the answer true.
            var refused = Volatile.Read(ref _refused);
            var started = Volatile.Read(ref _started);
            return started > 1 || started > refused;
        }
    }

    /// <summary>
    /// Call it before every write to Dataverse, before a token is given to a handler, and before a service call other than GET,
    /// HEAD and a registered question (<see cref="ServiceBuilder.Asks"/>), unless the call is a check (<see cref="CallState.IsCheck"/>).
    /// GET and HEAD count too when the host says so (<see cref="ServiceBuilder.Changes"/>, <see cref="ServiceRequests.HasEffect"/>).
    /// A question that Dataverse wants as POST is no write. In a read-only operation it throws.
    /// </summary>
    /// <param name="what">For the message, such as "update of a row".</param>
    public void Begin(string what)
    {
        ThrowIfReadOnly(what);
        Interlocked.Increment(ref _started);
        _watch.Value?.Begin();
    }

    /// <summary>
    /// The other side has said that it did nothing: 400, 403, 404, 412, or 429 and 503 with an answer of Dataverse itself. Never
    /// after a timeout or a lost connection.
    /// </summary>
    public void Refused()
    {
        Interlocked.Increment(ref _refused);
        _watch.Value?.Refused();
    }

    /// <summary>
    /// A client of Portaqor gives this exception to the consumer. A watch can then tell a request that never left from other code that failed.
    /// </summary>
    public void Failed(Exception exception) => _watch.Value?.Failed(exception);

    /// <summary>Runs code and watches what it, and everything that it starts, sends with the clients of Portaqor.</summary>
    public async Task<T> WatchAsync<T>(EffectWatch watch, Func<Task<T>> run)
    {
        // Set inside an async method, so it ends with this method and never reaches the caller.
        _watch.Value = watch;
        return await run();
    }

    /// <summary>For changes that are only stored in the database.</summary>
    public void ThrowIfReadOnly(string what)
    {
        if (readOnly) throw new InvalidOperationException($"This operation is registered with ReadOnly, so the {what} is not possible.");
    }
}
