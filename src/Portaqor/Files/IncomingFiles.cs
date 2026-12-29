using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <inheritdoc cref="IIncomingFiles"/>
internal sealed class IncomingFiles(TemporaryFiles temporary, PortaqorSettings settings, TimeProvider time) : IIncomingFiles
{
    public async Task<IReceivedFile> ReceiveAsync(
        CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken)
    {
        var (safeName, type) = Identify(rule, name);
        var scanner = Scanner(call, rule);
        if (scanner is null && rule.Check is null) return new PassedFile(safeName, type.ContentType, await CheckedStream.StartAsync(content, rule.MaxBytes, type, cancellationToken));

        var stored = await StoreAsync(call, rule, safeName, type, content, scanner, cancellationToken);
        return new StoredCopy(temporary, stored, Open(call, stored, Gone));
    }

    public async Task<StoredFile> StoreAsync(
        CallState call, FileRule rule, string? name, string? contentType, Stream content, CancellationToken cancellationToken)
    {
        var (safeName, type) = Identify(rule, name);
        var stored = await StoreAsync(call, rule, safeName, type, content, Scanner(call, rule), cancellationToken);
        return new StoredFile(stored.Id, stored.Name, stored.Hash, stored.Size);
    }

    public async Task<StoredFile> CopyAsync(CallState call, FileRule rule, IncomingFile file, CancellationToken cancellationToken)
    {
        await using var content = await file.OpenReadAsync(cancellationToken);
        return await StoreAsync(call, rule, file.Name, file.ContentType, content, cancellationToken);
    }

    public void Attach(UnitOfWork work, Guid fileId, Guid jobId) => temporary.Attach(work, fileId, jobId);

    public async Task<IncomingFile> OpenAsync(CallState call, Guid fileId, CancellationToken cancellationToken)
    {
        StoredContent? stored;
        using (call.Timings.Measure(CallPart.Database)) stored = await temporary.FindAsync(fileId, call.Lease!.Value.JobId, cancellationToken);
        var file = Open(call, stored ?? throw Lost(), Lost);
        // The handler should not begin with a file that is gone.
        await using (await file.OpenReadAsync(cancellationToken)) return file;

        static Exception Lost() => new PermanentJobException("The file is no longer available. Please upload the file again.") { Reason = "file_gone" };
    }

    public Task DeleteAsync(Guid fileId, CancellationToken cancellationToken) => temporary.DeleteAsync(fileId);

    public Task ReleaseAsync(Guid fileId) => temporary.ReleaseAsync(fileId);

    private static (string Name, FileType Type) Identify(FileRule rule, string? name)
    {
        if (FileNames.Clean(name ?? "") is not { } clean) throw PortaqorException.InvalidField("file", "The file needs a name.");
        var extension = FileNames.Extension(clean);
        return rule.Extensions.Contains(extension)
            ? (clean, FileType.Of(extension))
            : throw new PortaqorException(ErrorCode.WrongType, $"Files of the type '{extension}' are not accepted.");
    }

    private IFileScanner? Scanner(CallState call, FileRule rule)
    {
        var scanner = call.Services.GetService<IFileScanner>();
        if (scanner is null && (settings.Files.RequireScanner || rule.Inspection?.RequireScanner is true))
            throw new PortaqorException(ErrorCode.Unavailable, "A required file scanner is unavailable.");
        return scanner;
    }

    private TimeSpan Duration(TimeSpan? requested) => requested < settings.Files.Scan ? requested.Value : settings.Files.Scan;

    private static PortaqorException Gone() => new(ErrorCode.Unavailable, "The temporary copy of a file was lost.");

    /// <summary>Stores, completes and scans a file. When one of them fails, nothing is left.</summary>
    private async Task<StoredContent> StoreAsync(
        CallState call, FileRule rule, string name, FileType type, Stream content, IFileScanner? scanner, CancellationToken cancellationToken)
    {
        var isChecked = scanner is not null || rule.Check is not null;
        var maxBytes = Math.Min(rule.MaxBytes, settings.Files.MaxMb * 1024L * 1024L);
        // A file of the wrong type should not take a place first.
        await using var incoming = await CheckedStream.StartAsync(content, maxBytes, type, cancellationToken);
        var file = new NewFile(Guid.CreateVersion7(), name, type.ContentType);
        var slot = await temporary.ReserveAsync(call, file, maxBytes, isChecked, cancellationToken);
        try
        {
            var hash = await SaveAsync(file.Id, incoming, cancellationToken);
            using (call.Timings.Measure(CallPart.Database)) await temporary.CompleteAsync(file.Id, slot, incoming.Size, hash, cancellationToken);
            var stored = new StoredContent(file.Id, name, type.ContentType, incoming.Size, hash, slot);
            // The scanner first: the check of the host's own code should not read a harmful file.
            if (scanner is not null) await ScanAsync(scanner, Open(call, stored, Gone), rule.Inspection, cancellationToken);
            if (rule.Check is { } check) await CheckAsync(call, check, Open(call, stored, Gone), rule.Inspection, cancellationToken);
            if (isChecked) await temporary.MarkCleanAsync(stored.Id, cancellationToken);
            return stored;
        }
        catch (Exception)
        {
            await temporary.DeleteAsync(file.Id);
            throw;
        }
    }

    private async Task<byte[]> SaveAsync(Guid id, CheckedStream content, CancellationToken cancellationToken)
    {
        try
        {
            await temporary.SaveAsync(id, content, cancellationToken);
        }
        catch (Exception exception)
        {
            content.ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();
            if (exception is PortaqorException) throw;
            throw new PortaqorException(ErrorCode.Unavailable, "The store for temporary files did not save a file.", exception);
        }

        content.ThrowIfFailed();
        return content.Hash ?? throw new InvalidOperationException("The store for temporary files has not read a file to its end.");
    }

    private async Task ScanAsync(IFileScanner scanner, IncomingFile file, FileInspection? inspection, CancellationToken cancellationToken)
    {
        using var end = new CancellationTokenSource(Duration(inspection?.ScanTimeout), time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, end.Token);
        bool isClean;
        try
        {
            isClean = await WithinLimitAsync(token => scanner.IsCleanAsync(file, token), limit.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "The file scanner failed or took too long, so the file is refused.", exception);
        }

        if (!isClean) throw new PortaqorException(ErrorCode.WrongType, "The file scanner refused the file.");
    }

    /// <summary>What the registration itself wants of its file.</summary>
    private async Task CheckAsync(CallState call, FileCheckRule check, IncomingFile file, FileInspection? inspection, CancellationToken cancellationToken)
    {
        using var end = new CancellationTokenSource(Duration(inspection?.CheckTimeout), time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, end.Token);
        string? problem;
        try
        {
            problem = await WithinLimitAsync(token => check.Create(call.Services).FindProblemAsync(file, token), limit.Token);
        }
        catch (Exception exception) when (end.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PortaqorException(ErrorCode.Unavailable, $"The file check {check.Type.Name} took too long, so the file is refused.", exception);
        }

        if (problem is null) return;
        throw PortaqorException.InvalidField("file", inspection?.HideCheckMessage is true || string.IsNullOrWhiteSpace(problem) ? "The file is not accepted here." : problem);
    }

    // A scanner or parser can block before its first await, or ignore cancellation and fail after the timeout.
    private static async Task<T> WithinLimitAsync<T>(Func<CancellationToken, Task<T>> check, CancellationToken token)
    {
        var running = Task.Run(() => check(token), token);
        _ = running.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        var result = await running.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private StoredIncomingFile Open(CallState call, StoredContent stored, Func<Exception> lost) => new(stored.Name, stored.ContentType, async cancellationToken =>
    {
        await call.Gate.PassAsync(cancellationToken);
        return await temporary.OpenAsync(stored, lost, cancellationToken) ?? throw lost();
    });

    /// <summary>The request itself. It is read once.</summary>
    private sealed class PassedFile(string name, string contentType, CheckedStream content) : IncomingFile, IReceivedFile
    {
        private int _isOpen;

        public override string Name => name;

        public override string ContentType => contentType;

        public IncomingFile File => this;

        public byte[]? Hash => content.Hash;

        public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => Interlocked.Exchange(ref _isOpen, 1) == 0
            ? Task.FromResult<Stream>(content)
            : throw new InvalidOperationException("The file of an operation is the request itself and can be read once. Start a job with it to read it again.");

        public ValueTask DisposeAsync() => content.DisposeAsync();
    }

    /// <summary>A scanned copy that lives as long as the call.</summary>
    private sealed class StoredCopy(TemporaryFiles temporary, StoredContent stored, IncomingFile file) : IReceivedFile
    {
        public IncomingFile File => file;

        public byte[]? Hash => stored.Hash;

        public async ValueTask DisposeAsync() => await temporary.DeleteAsync(stored.Id);
    }

    private sealed class StoredIncomingFile(string name, string contentType, Func<CancellationToken, Task<Stream>> open) : IncomingFile
    {
        public override string Name => name;

        public override string ContentType => contentType;

        public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => open(cancellationToken);
    }
}
