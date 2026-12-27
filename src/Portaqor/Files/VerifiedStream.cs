using System.Security.Cryptography;

namespace Portaqor.Files;

/// <summary>
/// The content of a temporary file on its way out. At the end it is compared with what was stored, so nobody takes a part of a file, or
/// another one, for the whole.
/// </summary>
/// <param name="content">Is disposed with this stream.</param>
/// <param name="size">Bytes that were stored.</param>
/// <param name="hash">SHA-256 of them.</param>
/// <param name="lost">Makes the exception for a file that is not complete.</param>
internal sealed class VerifiedStream(Stream content, long size, byte[] hash, Func<Exception> lost) : ForwardStream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _read;
    private bool _isOver;
    private bool _disposed;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || _isOver) return 0;
        var count = await content.ReadAsync(buffer, cancellationToken);
        _read += count;
        if (count > 0)
        {
            _hash.AppendData(buffer.Span[..count]);
            if (_read <= size) return count;
        }

        if (_read != size || !CryptographicOperations.FixedTimeEquals(_hash.GetHashAndReset(), hash)) throw lost();
        _isOver = true;
        return 0;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            await content.DisposeAsync();
        }
        finally
        {
            _hash.Dispose();
            await base.DisposeAsync();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _hash.Dispose();
            content.Dispose();
        }

        base.Dispose(disposing);
    }
}
