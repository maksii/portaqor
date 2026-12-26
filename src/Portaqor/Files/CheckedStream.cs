using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Portaqor.Files;

/// <summary>
/// The content of a file on its way in. It counts, compares the content with the type and computes the hash while somebody else reads it.
/// A problem is thrown by the read that meets it, so whoever reads never sees the end of a refused file.
/// </summary>
internal sealed class CheckedStream : ForwardStream
{
    public const int HeadLength = 512;

    private readonly Stream _content;
    private readonly long _maxBytes;
    private readonly OfficeParts? _parts;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private ReadOnlyMemory<byte> _head;
    private ExceptionDispatchInfo? _failure;

    private CheckedStream(Stream content, long maxBytes, FileType type, ReadOnlyMemory<byte> head)
    {
        _content = content;
        _maxBytes = maxBytes;
        _parts = type.MainPart is { } part ? new OfficeParts(part) : null;
        _head = head;
    }

    /// <summary>Bytes read so far.</summary>
    public long Size { get; private set; }

    /// <summary>SHA-256. Null until the end was read.</summary>
    public byte[]? Hash { get; private set; }

    /// <summary>Reads the first bytes and refuses a file that does not start like its type.</summary>
    /// <param name="content">Is not disposed.</param>
    /// <param name="maxBytes">One byte more throws <see cref="ErrorCode.TooLarge"/>.</param>
    /// <param name="type">Follows from the extension.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    public static async Task<CheckedStream> StartAsync(Stream content, long maxBytes, FileType type, CancellationToken cancellationToken)
    {
        var head = new byte[HeadLength];
        var length = await content.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        return type.Fits(head.AsSpan(0, length))
            ? new CheckedStream(content, maxBytes, type, head.AsMemory(0, length))
            : throw new PortaqorException(ErrorCode.WrongType, "The first bytes do not belong to the type that the file name says.");
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // A reader that tries again must not take the rest for the whole file.
        _failure?.Throw();
        if (buffer.IsEmpty || Hash is not null) return 0;
        try
        {
            var count = await ReadNextAsync(buffer, cancellationToken);
            Check(buffer.Span[..count]);
            return count;
        }
        catch (Exception exception)
        {
            _failure = ExceptionDispatchInfo.Capture(exception);
            throw;
        }
    }

    /// <summary>
    /// Throws what a read has thrown, if one has. Libraries of stores wrap the exceptions of the stream that they read, and then the caller
    /// would not learn that the file is too large.
    /// </summary>
    public void ThrowIfFailed() => _failure?.Throw();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }

    private async ValueTask<int> ReadNextAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (_head.IsEmpty) return await _content.ReadAsync(buffer, cancellationToken);
        var count = Math.Min(_head.Length, buffer.Length);
        _head[..count].CopyTo(buffer);
        _head = _head[count..];
        return count;
    }

    private void Check(ReadOnlySpan<byte> data)
    {
        Size += data.Length;
        if (Size > _maxBytes) throw new PortaqorException(ErrorCode.TooLarge, $"The file has more than {_maxBytes} bytes.");
        if (data.IsEmpty)
        {
            if (_parts?.AreComplete() == false) throw new PortaqorException(ErrorCode.WrongType, "The file is a ZIP file without the parts of its Office type.");
            Hash = _hash.GetHashAndReset();
            return;
        }

        _hash.AppendData(data);
        _parts?.Append(data);
    }
}
