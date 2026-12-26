namespace Portaqor.IntegrationTests.Files;

/// <summary>
/// A replacement for the built-in store, as a consumer would write one: it uses only the public interface. Bytes get their final name when they
/// are complete, so a part of a file is never readable.
/// </summary>
internal sealed class LocalDiskStore(string folder) : ITemporaryFileStore, IDisposable
{
    /// <summary>What the next call throws, like a store that is down.</summary>
    public Exception? Fault { get; set; }

    public int FileCount => Directory.GetFiles(folder).Length;

    public static LocalDiskStore Create() => new(Directory.CreateTempSubdirectory("pq-files-").FullName);

    public async Task SaveAsync(Guid id, Stream content, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        var part = PathOf(id) + ".part";
        try
        {
            // Shared for deletion, so that a save that hangs cannot keep its bytes on the disk.
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 81920, useAsync: true))
                await content.CopyToAsync(file, cancellationToken);
            File.Move(part, PathOf(id));
        }
        catch (Exception exception)
        {
            File.Delete(part);
            // Libraries of cloud stores wrap what the stream throws, also a file that is too large.
            throw new InvalidOperationException("The upload failed.", exception);
        }
    }

    public Task<Stream?> OpenReadAsync(Guid id, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        return Task.FromResult<Stream?>(File.Exists(PathOf(id)) ? File.OpenRead(PathOf(id)) : null);
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        File.Delete(PathOf(id));
        // After a crash of Portaqor.
        File.Delete(PathOf(id) + ".part");
        return Task.CompletedTask;
    }

    /// <summary>Changes the stored bytes from outside.</summary>
    public void Overwrite(Guid id, byte[] bytes) => File.WriteAllBytes(PathOf(id), bytes);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private string PathOf(Guid id) => Path.Combine(folder, id.ToString("N"));

    private void ThrowIfDown()
    {
        if (Fault is not null) throw Fault;
    }
}
