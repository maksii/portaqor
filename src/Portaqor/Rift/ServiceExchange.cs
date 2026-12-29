using Portaqor.Calls;

namespace Portaqor.Rift;

/// <summary>
/// One request to a service and its answer, up to the last byte. It holds a slot of the service and the time limit; both end together, also when a
/// handler forgets to read or dispose the answer.
/// </summary>
internal sealed class ServiceExchange : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _limit;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _caller;
    private Stream? _body;
    private int _isOver;

    /// <summary>The caller has taken the slot.</summary>
    public ServiceExchange(SemaphoreSlim slots, TimeSpan limit, TimeProvider time, CancellationToken cancellationToken)
    {
        _slots = slots;
        _caller = cancellationToken;
        _limit = new CancellationTokenSource(limit, time);
        Limit = _limit.Token;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Limit);
        Token = _stop.Token;
    }

    /// <summary>Cancelled at the time limit.</summary>
    public CancellationToken Limit { get; }

    /// <summary>For the request until its headers arrive: the time limit, or the end of the caller.</summary>
    public CancellationToken Token { get; }

    /// <summary>Most reads have no cancellation of their own, or use the same token as the request.</summary>
    public CancellationToken? ReadToken(CancellationToken token) =>
        !token.CanBeCanceled || token == Limit ? Limit : token == _caller || token == Token ? Token : null;

    /// <summary>From now on the time limit closes the answer.</summary>
    public void Follow(Stream body)
    {
        _body = body;
        Limit.Register(static state => ((ServiceExchange)state!).Dispose(), this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isOver, 1) != 0) return;
        _body?.Dispose();
        _slots.Release();
        _stop.Dispose();
        _limit.Dispose();
    }
}

/// <summary>The body of an answer. It counts what arrives, because the length in the header can be missing or wrong.</summary>
internal sealed class LimitedStream(Stream inner, long limit, ServiceExchange exchange, string service, CallTimings timings) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count;
        try
        {
            var token = exchange.ReadToken(cancellationToken);
            using var stop = token is null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, exchange.Limit) : null;
            using (timings.Measure(CallPart.Service)) count = await inner.ReadAsync(buffer, token ?? stop!.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            var reason = exchange.Limit.IsCancellationRequested ? "did not finish its answer in time" : "broke off its answer";
            exchange.Dispose();
            throw new PortaqorException(ErrorCode.Unavailable, $"The service '{service}' {reason}.", exception);
        }

        if (count == 0 && buffer.Length > 0) exchange.Dispose();
        _read += count;
        if (_read <= limit) return count;
        exchange.Dispose();
        throw TooLarge(service, limit);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read the answer of a service asynchronously.");

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public static PortaqorException TooLarge(string service, long limit) =>
        new(ErrorCode.Failed, $"The answer of the service '{service}' is larger than {limit / (1024 * 1024)} MB. The limit is MaxResponseMb.");

    protected override void Dispose(bool disposing)
    {
        if (disposing) exchange.Dispose();
        base.Dispose(disposing);
    }
}
