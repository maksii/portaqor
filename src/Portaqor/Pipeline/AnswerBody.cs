using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Echo;

namespace Portaqor.Pipeline;

/// <summary>
/// Who an answer is for, once the edge knows it. Without this an answer counts for the network of the caller's address, as a public one.
/// </summary>
/// <param name="Environment">For the log and the metrics.</param>
/// <param name="Site">For the log and the metrics.</param>
/// <param name="Originator">For the log.</param>
/// <param name="Caller">Whose share of the room it is.</param>
/// <param name="Reference">Of the call, for a refusal.</param>
/// <param name="IsPublic">Nobody is known, so the room is that of public work.</param>
internal sealed record AnswerOwner(string Environment, string Site, string Originator, string Caller, string Reference, bool IsPublic);

/// <summary>
/// The body of every answer of the application: of Portaqor's calls, errors, files, streams and pages, and of what the host maps beside them.
/// Nothing else bounds what waits for a caller, so this is the only place that does. A write that has to wait for the caller holds its bytes in
/// the <see cref="AnswerRoom"/>, and has <c>Live:SlowReader</c> and a second more for each 32 KB. While an answer holds room, all its waiting
/// together has no more than that either; without room each write counts for itself, so that a stream of small events that each wait a moment
/// goes on. After that the request is broken off: the connection of HTTP/1.1, the stream of HTTP/2. One object for each request.
/// </summary>
internal sealed class AnswerBody : IHttpResponseBodyFeature, IDisposable
{
    /// <summary>The web server holds about this much for a request whatever happens, so this much needs no room.</summary>
    public const int Small = 65_536;

    /// <summary>A caller must take at least this many bytes in a second, on average.</summary>
    private const int Speed = 32_768;

    private readonly HttpContext _http;
    private readonly IHttpResponseBodyFeature _inner;
    private readonly AnswerRoom _room;
    private readonly PortaqorSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Body _stream;
    private readonly Pipe _writer;

    private long _unflushed;
    private long _sent;
    private TimeSpan _waited;

    /// <summary>What a source outside the writes holds, such as the block of a file. See <see cref="TryKeep"/>.</summary>
    private long _kept;

    private long _held;
    private string? _holder;
    private bool _isPublic;
    private bool _isRefused;

    public AnswerBody(HttpContext http, IHttpResponseBodyFeature inner, AnswerRoom room, PortaqorSettings settings, TimeProvider time, ILogger logger)
    {
        (_http, _inner, _room, _settings, _time, _logger) = (http, inner, room, settings, time, logger);
        _stream = new Body(this);
        _writer = new Pipe(this);
    }

    public Stream Stream => _stream;

    public PipeWriter Writer => _writer;

    public void DisableBuffering() => _inner.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

    public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        file.Position = offset;
        var piece = ArrayPool<byte>.Shared.Rent(Small);
        try
        {
            for (var left = count ?? file.Length - offset; left > 0;)
            {
                var length = await file.ReadAsync(piece.AsMemory(0, (int)Math.Min(Small, left)), cancellationToken);
                if (length == 0) break;
                await SendAsync(piece.AsMemory(0, length), cancellationToken);
                left -= length;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(piece);
        }
    }

    public async Task CompleteAsync()
    {
        await EndAsync();
        await _inner.CompleteAsync();
    }

    /// <summary>Sends what a writer has left, with the same bounds as every other write.</summary>
    public async Task EndAsync()
    {
        if (_unflushed > 0) await FlushAsync(CancellationToken.None);
    }

    /// <summary>
    /// Takes room for bytes that are held while they are sent, before anything of them is read or written: the events of a catch-up, a block of a
    /// file. False when there is none. Zero gives it back.
    /// </summary>
    public bool TryKeep(long bytes)
    {
        _kept = bytes > Small ? bytes : 0;
        if (Hold(0)) return true;
        _kept = 0;
        Hold(0);
        return false;
    }

    /// <summary>
    /// The call has done what it was asked to do, and only its answer is left. "Come again" would say that nothing has happened.
    /// </summary>
    public bool HasRun { get; set; }

    /// <summary>
    /// What is answered when there is no room and nothing has been sent yet: that there is none, or for a call that has run what a repetition with
    /// its request key gets, so that the page and the record of the key agree. Else the request is broken off.
    /// </summary>
    public async Task RefuseAsync()
    {
        if (_isRefused) return;
        _isRefused = true;
        var response = _http.Response;
        if (response.HasStarted || _unflushed > 0)
        {
            _http.Abort();
            return;
        }

        var (status, code, title) = HasRun ? (StatusCodes.Status200OK, ErrorCodes.AlreadyDone, "OK") : ErrorCodes.Describe(ErrorCode.Unavailable);
        var body = ErrorMapper.Compose(status, code, title, _http.Features.Get<AnswerOwner>()?.Reference ?? "-", null);
        response.StatusCode = status;
        response.ContentType = HasRun ? "application/json" : "application/problem+json";
        response.ContentLength = body.Length;
        if (!HasRun) response.Headers.RetryAfter = ((long)ErrorMapper.UsualPause.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        response.Headers.Remove("Content-Disposition");
        await _inner.Writer.WriteAsync(body);
    }

    public void Dispose()
    {
        _kept = 0;
        _unflushed = 0;
        Hold(0);
    }

    /// <summary>Holds room for what waits now. A small write needs none.</summary>
    private bool Hold(long waiting)
    {
        var wanted = Math.Max(_kept, waiting > Small ? waiting : 0);
        if (wanted == _held) return true;
        if (wanted < _held)
        {
            _room.Release(_holder!, _held - wanted, _isPublic);
            _held = wanted;
            return true;
        }

        // The forwarded address is known only once the middleware of the proxy has run, so this is read here.
        if (_holder is null)
        {
            var owner = _http.Features.Get<AnswerOwner>();
            (_holder, _isPublic) = (owner?.Caller ?? PublicCalls.Network(_http.Connection.RemoteIpAddress), owner?.IsPublic ?? true);
        }

        if (!_room.TryHold(_holder, wanted - _held, _isPublic)) return false;
        _held = wanted;
        return true;
    }

    private async ValueTask<FlushResult> SendAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        if (_isRefused) return default;
        var total = content.Length + _unflushed;
        if (!Hold(total))
        {
            await RefuseAsync();
            return default;
        }

        var aborted = _http.RequestAborted;
        using var ends = EndsWith(cancellationToken, aborted);
        var end = ends?.Token ?? aborted;
        FlushResult result = default;
        do
        {
            // In pieces, so that the web server does not copy all of a large answer at once.
            var piece = content[..Math.Min(content.Length, Small)];
            content = content[piece.Length..];
            var bytes = piece.Length + _unflushed;
            _unflushed = 0;
            result = await SentAsync(WaitAsync(_inner.Writer.WriteAsync(piece, end), bytes), cancellationToken, aborted);
        }
        while (!content.IsEmpty && !result.IsCompleted && !result.IsCanceled);

        Hold(0);
        return result;
    }

    private async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken)
    {
        if (_isRefused) return default;
        var bytes = _unflushed;
        if (!Hold(bytes))
        {
            await RefuseAsync();
            return default;
        }

        _unflushed = 0;
        var aborted = _http.RequestAborted;
        using var ends = EndsWith(cancellationToken, aborted);
        var result = await SentAsync(WaitAsync(_inner.Writer.FlushAsync(ends?.Token ?? aborted), bytes), cancellationToken, aborted);
        Hold(0);
        return result;
    }

    /// <summary>
    /// Every write ends with the request, whatever the token of its writer. Over HTTP/2 the abort of a stream leaves a write that waits for a
    /// connection which the caller does not read, with all that it holds, until the web server gives up the connection many minutes later.
    /// </summary>
    private static CancellationTokenSource? EndsWith(CancellationToken writer, CancellationToken aborted) =>
        writer.CanBeCanceled && writer != aborted ? CancellationTokenSource.CreateLinkedTokenSource(writer, aborted) : null;

    /// <summary>A write that ended with the request is thrown away, as the web server does it: only the writer's own token throws.</summary>
    private static async ValueTask<FlushResult> SentAsync(ValueTask<FlushResult> write, CancellationToken writer, CancellationToken aborted)
    {
        try
        {
            return await write;
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested && !writer.IsCancellationRequested)
        {
            return new FlushResult(isCanceled: false, isCompleted: true);
        }
    }

    private ValueTask<FlushResult> WaitAsync(ValueTask<FlushResult> write, long bytes)
    {
        if (_held > 0) _sent += bytes;
        // Nothing waits, so nothing is timed and nothing is allocated.
        return write.IsCompleted ? write : TimedAsync(write.AsTask(), bytes);
    }

    private async ValueTask<FlushResult> TimedAsync(Task<FlushResult> write, long bytes)
    {
        var slowest = _settings.Live.SlowReader;
        var limit = slowest + TimeSpan.FromSeconds((double)bytes / Speed);
        // The time for the whole matters only while the answer holds room. A stream lives long, and its small events earn almost no time.
        var isHeld = _held > 0;
        if (isHeld)
        {
            var forAll = slowest + TimeSpan.FromSeconds((double)_sent / Speed) - _waited;
            if (forAll < limit) limit = forAll;
        }

        var began = _time.GetTimestamp();
        using var late = new CancellationTokenSource(limit > TimeSpan.Zero ? limit : TimeSpan.FromMilliseconds(1), _time);
        try
        {
            await using var broken = late.Token.UnsafeRegister(static body => ((AnswerBody)body!).BreakOff(), this);
            return await write;
        }
        finally
        {
            if (isHeld) _waited += _time.GetElapsedTime(began);
        }
    }

    private void BreakOff()
    {
        var owner = _http.Features.Get<AnswerOwner>();
        var (environment, site, originator) = (owner?.Environment ?? "-", owner?.Site ?? "-", owner?.Originator ?? "-");
        EchoLog.SlowReader(_logger, environment, site, originator);
        LiveMetrics.SlowReaders.Add(1, new KeyValuePair<string, object?>("environment", environment), new KeyValuePair<string, object?>("site", site));
        _http.Abort();
    }

    private sealed class Pipe(AnswerBody body) : PipeWriter
    {
        public override bool CanGetUnflushedBytes => true;

        public override long UnflushedBytes => body._unflushed;

        public override void Advance(int bytes)
        {
            if (body._isRefused) return;
            body._inner.Writer.Advance(bytes);
            body._unflushed += bytes;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => body._isRefused ? new byte[Math.Max(sizeHint, 256)] : body._inner.Writer.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => body.FlushAsync(cancellationToken);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default) => body.SendAsync(source, cancellationToken);

        public override void CancelPendingFlush() => body._inner.Writer.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => body._inner.Writer.Complete(exception);
    }

    private sealed class Body(AnswerBody body) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await body.SendAsync(buffer, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async Task FlushAsync(CancellationToken cancellationToken) => await body.FlushAsync(cancellationToken);

        // The web server refuses to write and flush without waiting, and so does this.
        public override void Write(byte[] buffer, int offset, int count) => body._inner.Stream.Write(buffer, offset, count);

        public override void Flush() => body._inner.Stream.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
