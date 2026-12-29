using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Pipeline;

namespace Portaqor.Echo;

/// <summary>The credential travels in the invocation, never in a WebSocket URL or the negotiation.</summary>
internal sealed class SignalRFollow
{
    public string? Site { get; init; }
    public string? Client { get; init; }
    public string? Authorization { get; init; }
    public string? JobKey { get; init; }
    public string? Information { get; init; }
    public string? Body { get; init; }
}

/// <summary>One part of the same UTF-8 stream, or the problem details of a refused opening.</summary>
internal sealed record SignalRChunk(int Status, string Data, string? RetryAfter);

/// <summary>
/// Maps a SignalR stream invocation to the events endpoint. It has its own request scope, cancellation and bounded
/// response pipe. The connection supplies the origin and address. Every invocation goes through the page edge,
/// including the token check, limits, visitor key, audit, expiry, access checks, replay and audience changes.
/// </summary>
internal sealed class EventsHub(
    EventsEndpoint events, IServiceProvider services, AnswerRoom room, PortaqorSettings settings, TimeProvider time, ILogger<EventsHub> logger) : Hub
{
    public async IAsyncEnumerable<SignalRChunk> Follow(SignalRFollow input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (input is null || Context.GetHttpContext() is not { } connection) yield break;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Context.ConnectionAborted);
        var response = new SignalRResponse(stop);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Features.Set<IHttpRequestLifetimeFeature>(response);
        http.Features.Set<IHttpResponseFeature>(response);
        http.Connection.RemoteIpAddress = connection.Connection.RemoteIpAddress;
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(input.Body ?? ""), writable: false);
        var request = http.Request;
        request.Method = HttpMethods.Post;
        request.RouteValues["site"] = input.Site;
        request.ContentType = "application/json";
        request.ContentLength = body.Length;
        request.Body = body;
        request.Headers.Origin = connection.Request.Headers.Origin;
        request.Headers["Sec-Fetch-Site"] = connection.Request.Headers["Sec-Fetch-Site"];
        request.Headers.Authorization = input.Authorization;
        request.Headers[PageHeaders.JobKey] = input.JobKey;
        request.Headers[PageHeaders.Information] = input.Information;
        request.Headers[PageHeaders.Client] = input.Client;

        using var answer = new AnswerBody(http, response, room, settings, time, logger);
        http.Features.Set<IHttpResponseBodyFeature>(answer);
        http.Features.Set(answer);
        var send = SendAsync(http, response, answer);
        try
        {
            await foreach (var chunk in response.ReadAsync(stop.Token)) yield return chunk;
        }
        finally
        {
            await stop.CancelAsync();
            await response.Reader.CompleteAsync();
            await send;
        }
    }

    private async Task SendAsync(HttpContext http, SignalRResponse response, AnswerBody answer)
    {
        try
        {
            await events.RunAsync(http);
            await answer.EndAsync();
        }
        finally
        {
            await response.Writer.CompleteAsync();
            await http.Request.BodyReader.CompleteAsync();
        }
    }

    /// <summary>
    /// Only complete event frames are flushed. Read them in bounded pieces, ending before a split UTF-8 character.
    /// When SignalR stops reading, the pipe blocks the writer and the usual slow-reader timeout ends the call.
    /// </summary>
    private sealed class SignalRResponse(CancellationTokenSource stop) : HttpResponseFeature, IHttpResponseBodyFeature, IHttpRequestLifetimeFeature
    {
        private readonly Pipe _pipe = new();
        private bool _started;

        public PipeReader Reader => _pipe.Reader;
        public PipeWriter Writer => _pipe.Writer;
        public Stream Stream => Writer.AsStream(leaveOpen: true);
        public override bool HasStarted => _started;
        public CancellationToken RequestAborted { get; set; } = stop.Token;
        public void Abort() => stop.Cancel();
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteAsync() => Writer.CompleteAsync().AsTask();
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<SignalRChunk> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (true)
            {
                var read = await Reader.ReadAsync(cancellationToken);
                var bytes = read.Buffer;
                if (!bytes.IsEmpty)
                {
                    _started = true;
                    var piece = StatusCode == StatusCodes.Status200OK ? Piece(bytes) : bytes;
                    yield return new SignalRChunk(StatusCode, Encoding.UTF8.GetString(piece), Headers.RetryAfter.FirstOrDefault());
                    Reader.AdvanceTo(piece.End);
                    if (piece.Length < bytes.Length) continue;
                }
                else Reader.AdvanceTo(bytes.End);

                if (read.IsCompleted) yield break;
            }
        }

        private static ReadOnlySequence<byte> Piece(ReadOnlySequence<byte> bytes)
        {
            const int max = 8192;
            if (bytes.Length <= max) return bytes;
            var reader = new SequenceReader<byte>(bytes);
            var length = max;
            while (reader.TryPeek(length, out var value) && (value & 0xC0) == 0x80) length--;
            return bytes.Slice(0, length);
        }
    }
}
