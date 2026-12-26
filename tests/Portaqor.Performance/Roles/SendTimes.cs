using System.Buffers;
using System.Buffers.Text;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;
using Portaqor.Performance.Lab;

namespace Portaqor.Performance.Roles;

/// <summary>
/// With PERF_SAMPLE=1: how long after its sending a message of the lab is handed to the server, for each stream. The time of sending is in the
/// message. What the client sees beyond this happens after the instance has given the message away.
/// </summary>
internal static class SendTimes
{
    public static async Task MeasureAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.Value?.EndsWith("/events", StringComparison.Ordinal) != true)
        {
            await next(context);
            return;
        }

        var body = context.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        context.Features.Set<IHttpResponseBodyFeature>(new Body(body));
        try
        {
            await next(context);
        }
        finally
        {
            context.Features.Set(body);
        }
    }

    private sealed class Body(IHttpResponseBodyFeature inner) : IHttpResponseBodyFeature
    {
        public Stream Stream => inner.Stream;
        public PipeWriter Writer { get; } = new Timed(inner.Writer);
        public void DisableBuffering() => inner.DisableBuffering();
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => inner.SendFileAsync(path, offset, count, cancellationToken);
        public Task CompleteAsync() => inner.CompleteAsync();
    }

    private sealed class Timed(PipeWriter inner) : PipeWriter
    {
        private readonly List<long> _waiting = [];
        private Memory<byte> _given;

        public override Memory<byte> GetMemory(int sizeHint = 0) => _given = inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override void Advance(int bytes)
        {
            var rest = (ReadOnlySpan<byte>)_given.Span[..bytes];
            while (rest.IndexOf("\"at\":"u8) is var found and >= 0)
            {
                // PostgreSQL writes a space after the colon.
                rest = rest[(found + 5)..].TrimStart((byte)' ');
                if (Utf8Parser.TryParse(rest, out long at, out _)) _waiting.Add(at);
            }

            _given = _given[bytes..];
            inner.Advance(bytes);
        }

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.FlushAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var at in _waiting) Sampler.Add("send", now - at);
            _waiting.Clear();
            return result;
        }

        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }
}
