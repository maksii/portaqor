using Portaqor;

namespace Sample.Hosting;

/// <summary>
/// Keeps the temporary files of jobs in a folder, in place of PostgreSQL. It shows how to write a store: a class that implements
/// <see cref="ITemporaryFileStore"/>, registered in the services of the host. A real one would use a volume that all instances share.
/// </summary>
/// <remarks>Off by default, because a container with a read-only file system has nowhere to write.</remarks>
public sealed class LocalDiskFileStore : ITemporaryFileStore
{
    private readonly string _folder;

    public LocalDiskFileStore(string folder) => _folder = Directory.CreateDirectory(folder).FullName;

    public async Task SaveAsync(Guid id, Stream content, CancellationToken cancellationToken)
    {
        // A part has a name of its own, so a save that fails or stops never leaves a readable file behind.
        var part = PathOf(id) + ".part";
        try
        {
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 81920, useAsync: true))
                await content.CopyToAsync(file, cancellationToken);
            File.Move(part, PathOf(id));
        }
        catch
        {
            File.Delete(part);
            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult<Stream?>(File.Exists(PathOf(id)) ? File.OpenRead(PathOf(id)) : null);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        File.Delete(PathOf(id));
        File.Delete(PathOf(id) + ".part");
        return Task.CompletedTask;
    }

    private string PathOf(Guid id) => Path.Combine(_folder, id.ToString("N"));
}
