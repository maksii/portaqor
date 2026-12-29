using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace Portaqor.Echo;

/// <summary>
/// One open stream: a short queue, and the request that writes it out. There is no task and no timer besides that request.
/// </summary>
internal sealed class LiveStream
{
    /// <summary>Events that can wait for a page. More means that it does not read.</summary>
    public const int MostWaiting = 256;

    private const int FlushAt = 32_768;

    private readonly Channel<StreamItem> _items = Channel.CreateBounded<StreamItem>(new BoundedChannelOptions(MostWaiting) { SingleReader = true });
    private readonly HttpContext _http;
    private readonly LiveStreams _owner;
    private readonly PipeWriter _output;
    private EventPosition? _safe;
    private int _unflushed;
    private List<Frame>? _batch;

    private volatile bool _isWriting;

    private int _isAborted;
    private volatile bool _hasEnded;

    public LiveStream(LiveStreams owner, HttpContext http, Receiver receiver, IReadOnlyList<FollowedTopic> topics, IPAddress? visitor)
    {
        _owner = owner;
        (_http, Receiver, Topics, Visitor) = (http, receiver, topics, visitor);
        _output = http.Response.BodyWriter;
    }

    public Receiver Receiver { get; }

    /// <summary>Only a signed-in page that requested wake-up hints uses queue space for them.</summary>
    public bool Notices { get; init; }

    /// <summary>Until the stream has begun also those that will be refused, because they count for the limits.</summary>
    public IReadOnlyList<FollowedTopic> Topics { get; set; }

    /// <summary>For the limit of visitors. Null for a contact.</summary>
    public IPAddress? Visitor { get; }

    /// <summary>False while the first answers about the topics are awaited.</summary>
    public bool HasBegun { get; set; }

    public bool HasEnded => _hasEnded;

    /// <summary>What the server told the page at the end. Null while the stream is open, and when the page or the connection ended it.</summary>
    public Frame? EndedBy { get; private set; }

    /// <summary>First presence publication for an opted-in form. Other streams never wait for the writer.</summary>
    public Task? PresenceReady { get; set; }

    /// <summary>Pages of others hear when this contact comes and goes.</summary>
    public bool AnnouncesPresence { get; set; }

    /// <summary>For a page that follows a scope with details: names it when it sets them. Others never see it. Null for every other stream.</summary>
    public Guid? PageId { get; set; }

    public string[]? AudienceRoles { get; set; }

    /// <summary>Start of the check that supplied this stream's grants. A new tab has its own until the first shared refresh.</summary>
    public long CheckedAt { get; set; }

    /// <summary>The earliest deadline of a scope with its own interval, independent of the last contact check.</summary>
    public long ScopeDeadline { get; set; } = long.MaxValue;

    /// <summary>By the clock of <see cref="TimeProvider.GetTimestamp"/>.</summary>
    public long EndsAt { get; set; }

    /// <summary>In which second of fifteen the stream gets its signal.</summary>
    public int Beat { get; set; }

    public bool IsWriting => _isWriting;

    /// <summary>False when the queue is full.</summary>
    public bool TryAdd(StreamItem item) => _hasEnded || _items.Writer.TryWrite(item) || _hasEnded;

    /// <summary>Sends what waits and then this event, and closes the stream in the ordinary way. False when the queue is full.</summary>
    public bool TryEnd(Frame reason)
    {
        if (_hasEnded) return true;
        EndedBy = reason;
        var added = _items.Writer.TryWrite(reason);
        Close();
        return added;
    }

    /// <summary>Breaks the connection off. What waits is lost, and the page asks for it again. False when that has been done before.</summary>
    public bool TryAbort()
    {
        if (Interlocked.Exchange(ref _isAborted, 1) == 1) return false;
        Close();
        _http.Abort();
        return true;
    }

    /// <summary>Writes until the stream ends or the page goes away.</summary>
    /// <param name="opening">What the page gets at once.</param>
    /// <param name="catchUp">Reads and writes what the page missed, with <see cref="Write"/>.</param>
    /// <param name="cancellationToken">The page went away.</param>
    public async Task RunAsync(IEnumerable<Frame> opening, Func<LiveStream, CatchUp, Task> catchUp, CancellationToken cancellationToken)
    {
        // Ends the wait below. Handing the token to the wait itself would cost memory for every event.
        await using var gone = cancellationToken.UnsafeRegister(static stream => ((LiveStream)stream!).Close(), this);
        await LiveStreams.WaitForPublicationAsync(PresenceReady, cancellationToken);
        if (Stopped(cancellationToken)) return;
        foreach (var frame in opening) Write(frame);
        if (!await FlushAsync()) return;
        while (await _items.Reader.WaitToReadAsync(CancellationToken.None))
        {
            while (_items.Reader.TryRead(out var item))
            {
                if (!await WriteNextAsync(item, catchUp, cancellationToken)) return;
            }

            if (!await FlushAsync()) return;
        }
    }

    // Closing a channel still lets its reader drain the queue. An aborted replay must never advance the page past the gap.
    private bool Stopped(CancellationToken token) => token.IsCancellationRequested || Volatile.Read(ref _isAborted) != 0;

    private ValueTask<bool> WriteNextAsync(StreamItem item, Func<LiveStream, CatchUp, Task> catchUp, CancellationToken token)
    {
        if (Stopped(token)) return ValueTask.FromResult(false);
        if (item is CatchUp missed) return CatchUpAsync(missed, catchUp);
        var frame = (Frame)item;
        if (frame.Check is { } check) return WriteBatchAsync(frame, check, token);
        Write(frame);
        return FlushIfFullAsync();
    }

    private ValueTask<bool> FlushIfFullAsync() => _unflushed < FlushAt ? ValueTask.FromResult(true) : FlushAsync();

    private async ValueTask<bool> CatchUpAsync(CatchUp missed, Func<LiveStream, CatchUp, Task> catchUp)
    {
        // What was there before must not wait for the database.
        if (missed.Topics.Length + missed.Lists.Length > 0 && !await FlushAsync()) return false;
        _safe = missed.Safe;
        await catchUp(this, missed);
        return await FlushIfFullAsync();
    }

    private async ValueTask<bool> WriteBatchAsync(Frame first, MessageCheck check, CancellationToken cancellationToken)
    {
        // Unchecked changes can sit between messages in a single write. Keep their order, but never carry
        // an approval across a flush, replay or another wait. Each write still checks its own audience.
        _batch ??= [];
        var batch = _batch;
        batch.Add(first);
        var bytes = _unflushed + first.Bytes.Length;
        while (bytes < FlushAt && batch.Count < MostWaiting && _items.Reader.TryPeek(out var next)
            && next is Frame frame && _items.Reader.TryRead(out _))
        {
            batch.Add(frame);
            bytes += frame.Bytes.Length;
        }

        try
        {
            var missing = await check.Store.CheckLiveAsync(batch).WaitAsync(cancellationToken);
            foreach (var ready in batch)
            {
                if (Stopped(cancellationToken)) return false;
                if (ready.Check is not { } key || missing?.Contains(key) != true) Write(ready);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable })
        {
            TryAbort();
            return false;
        }
        finally
        {
            batch.Clear();
        }

        return await FlushIfFullAsync();
    }

    /// <summary>Only for the code that runs in <see cref="RunAsync"/>.</summary>
    public void Write(Frame frame)
    {
        if (Volatile.Read(ref _isAborted) != 0) return;
        // A replay query, or the page itself, can be slower than a recheck. Keep the last safe position and ask again.
        if (frame.Recipients is { } audience && !_owner.MayWrite(this, audience))
        {
            TryAbort();
            return;
        }

        var bytes = _safe is { } safe && frame.Position is { } position && position > safe ? frame.BytesWithoutId : frame.Bytes;
        _output.Write(bytes);
        _unflushed += bytes.Length;
    }

    private void Close()
    {
        _hasEnded = true;
        _items.Writer.TryComplete();
    }

    /// <summary>Sends what is written, and waits until the page has taken most of it. False when the page is gone. Only as <see cref="Write"/>.</summary>
    public async ValueTask<bool> FlushAsync()
    {
        if (_unflushed == 0) return true;
        _isWriting = true;
        try
        {
            if ((await _output.FlushAsync(CancellationToken.None)).IsCompleted) return false;
            _unflushed = 0;
            return true;
        }
        finally
        {
            _isWriting = false;
        }
    }
}
