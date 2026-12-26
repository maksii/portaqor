using System.Security.Cryptography;
using Portaqor.Files;

namespace Portaqor.IntegrationTests.Files;

/// <summary>Contents of files, invented.</summary>
internal static class TestContent
{
    public static byte[] Pdf(int size)
    {
        var bytes = new byte[size];
        // The same in every run.
        new Random(size).NextBytes(bytes);
        "%PDF-"u8[..Math.Min(5, size)].CopyTo(bytes);
        return bytes;
    }

    public static async Task<byte[]> ReadAsync(IncomingFile file)
    {
        await using var content = await file.OpenReadAsync(TestContext.Current.CancellationToken);
        return await ReadAsync(content);
    }

    public static async Task<byte[]> ReadAsync(Stream content)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, TestContext.Current.CancellationToken);
        return copy.ToArray();
    }
}

/// <summary>
/// A request body that is made while it is read: a PDF of any size that needs no memory, and that can stop, break or wait in the middle.
/// </summary>
internal sealed class GeneratedBody(long size) : ForwardStream
{
    private readonly byte[] _block = TestContent.Pdf(64 * 1024);
    private long _position;

    /// <summary>Bytes that somebody has read.</summary>
    public long Position64 => Volatile.Read(ref _position);

    /// <summary>Called before each read with the position.</summary>
    public Func<long, CancellationToken, Task>? Before { get; init; }

    public static byte[] HashOf(long size)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = TestContent.Pdf(64 * 1024);
        for (var left = size; left > 0; left -= block.Length) hash.AppendData(block.AsSpan(0, (int)Math.Min(left, block.Length)));
        return hash.GetHashAndReset();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Before is not null) await Before(_position, cancellationToken);
        var start = (int)(_position % _block.Length);
        var count = (int)Math.Min(Math.Min(buffer.Length, _block.Length - start), size - _position);
        _block.AsMemory(start, count).CopyTo(buffer);
        Interlocked.Add(ref _position, count);
        return count;
    }
}

/// <summary>A scanner that a test scripts.</summary>
internal sealed class TestScanner(Func<IncomingFile, CancellationToken, Task<bool>> scan) : IFileScanner
{
    public Task<bool> IsCleanAsync(IncomingFile file, CancellationToken cancellationToken) => scan(file, cancellationToken);
}
