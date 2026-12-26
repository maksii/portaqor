using System.Buffers;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;

namespace Portaqor.Pipeline;

/// <summary>
/// The body of a request as a stream whose token ends a waiting read and leaves the reader usable. The token of
/// <see cref="HttpRequest.Body"/> abandons the read, and the server then cannot discard the rest of the body and logs an error, which anybody
/// could cause with a body that stands still.
/// </summary>
internal sealed class StoppableBody : Stream
{
    private readonly PipeReader reader;

    private StoppableBody(PipeReader reader) => this.reader = reader;

    /// <summary>It owns nothing: the server completes its reader.</summary>
    public static StoppableBody Of(HttpRequest request) => new(request.BodyReader);

    /// <summary>The sender left a read waiting or broke the body off. That is its doing, and no fault of the service.</summary>
    public bool IsUnsent { get; private set; }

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
        using var stop = cancellationToken.UnsafeRegister(static reader => ((PipeReader)reader!).CancelPendingRead(), reader);
        while (true)
        {
            Stopped(cancellationToken);
            ReadResult result;
            try
            {
                result = await reader.ReadAsync(CancellationToken.None);
            }
            catch (ConnectionAbortedException exception)
            {
                IsUnsent = true;
                throw new TaskCanceledException("The request was aborted.", exception);
            }
            catch (Exception exception) when (exception is BadHttpRequestException or IOException)
            {
                IsUnsent = true;
                throw;
            }

            var count = (int)Math.Min(result.Buffer.Length, buffer.Length);
            result.Buffer.Slice(0, count).CopyTo(buffer.Span);
            reader.AdvanceTo(result.Buffer.GetPosition(count));
            if (count > 0 || buffer.Length == 0) return count;
            Stopped(cancellationToken);
            if (result.IsCompleted) return 0;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // The server allows no blocking reads.
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read the body asynchronously.");

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Stopped(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested) return;
        IsUnsent = true;
        throw new OperationCanceledException(cancellationToken);
    }
}
