using System.Text.Json.Serialization;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <summary>
/// The five file operations. They run as normal operations, so rule, limits, request key and audit are the pipeline's work; the
/// record is already checked. This decides about the notes. Singleton.
/// </summary>
internal interface IFileOperations
{
    Task<FilePage> ListAsync(CallState call, FilesDefinition files, FileListInput input, CancellationToken cancellationToken);

    Task<FileInfo> UploadAsync(CallState call, FilesDefinition files, CancellationToken cancellationToken);

    /// <summary>The caller disposes the stream after it was sent.</summary>
    Task<OutgoingFile> DownloadAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken);

    Task<FileInfo> ReplaceAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken);

    Task DeleteAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken);
}

internal sealed record FileListInput(Guid RecordId, string? Page = null);

internal sealed record FileUploadInput(Guid RecordId);

internal sealed record FileInput(Guid RecordId, Guid FileId);

/// <remarks><c>Mine</c>: The caller may replace and delete it.</remarks>
internal sealed record FileInfo(Guid Id, string Name, string ContentType, long Size, DateTimeOffset CreatedOn, bool Mine);

internal sealed record FilePage(
    IReadOnlyList<FileInfo> Items, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextToken);

/// <summary>Files that come with a call. Singleton, safe for concurrent use.</summary>
internal interface IIncomingFiles
{
    /// <summary>
    /// Wraps the file part of a request whose operation passes it on. The size is counted, and name, extension and first bytes are
    /// checked while it is read. When the host has registered an <see cref="IFileScanner"/> or the
    /// rule has a check, it is stored temporarily and checked first.
    /// </summary>
    /// <remarks><c>content</c>: Read once and never disposed by this method.</remarks>
    /// <returns>Dispose it when the call is over; a temporary copy is then deleted.</returns>
    Task<IReceivedFile> ReceiveAsync(CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the file of a job completely, within the limits for contact, site and deployment, and scans it when an
    /// <see cref="IFileScanner"/> is registered. <c>Portaqor:Files:RequireScanner</c> only makes a missing one a startup error. The check of
    /// the rule follows. Everything is checked when this returns. A failure leaves nothing behind.
    /// </summary>
    /// <returns>For <c>JobStart.FileId</c>, with a hash for the request key.</returns>
    Task<StoredFile> StoreAsync(CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken);

    /// <summary>
    /// Copies a file that the running call received, for a job that its handler starts. The other rule applies as well.
    /// </summary>
    Task<StoredFile> CopyAsync(CallState call, FileRule rule, IncomingFile file, CancellationToken cancellationToken);

    /// <summary>Binds a stored file to its job in the unit of work that stores the job. Without this it is deleted after an hour.</summary>
    void Attach(UnitOfWork work, Guid fileId, Guid jobId);

    /// <summary>
    /// The file of a running job. When its content was lost it throws <see cref="PermanentJobException"/> with a text that asks to
    /// upload it again.
    /// </summary>
    Task<IncomingFile> OpenAsync(CallState call, Guid fileId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file that no job got. It never throws and finishes also when the token is cancelled, because then the file is just as useless;
    /// what fails is done by the next sweep.
    /// </summary>
    Task DeleteAsync(Guid fileId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the content of a file whose job may have ended. Call it after every commit that can end a job: a file that is still needed stays,
    /// because only the statements that end a job end its file. Without this call the next sweep does it within 10 seconds. Never throws.
    /// </summary>
    Task ReleaseAsync(Guid fileId);
}

/// <summary>A file during one call.</summary>
internal interface IReceivedFile : IAsyncDisposable
{
    IncomingFile File { get; }

    /// <summary>SHA-256 of the content. Null until somebody has read it to its end.</summary>
    byte[]? Hash { get; }
}

/// <remarks><c>Hash</c>: SHA-256 of the content.</remarks>
internal sealed record StoredFile(Guid Id, string Name, byte[] Hash, long Size);
