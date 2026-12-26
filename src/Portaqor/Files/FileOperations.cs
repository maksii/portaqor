using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Files;

/// <inheritdoc cref="IFileOperations"/>
/// <remarks>
/// A note that is hidden, missing or of another record is always <see cref="ErrorCode.Denied"/>, like a missing record. The log knows more.
/// </remarks>
internal sealed partial class FileOperations(
    IDataverseConnection dataverse,
    IApplicationConnection application,
    ITableCatalog catalog,
    IAccessControl access,
    NoteSettings settings,
    Registrations registrations,
    TimeProvider time,
    ILogger<FileOperations> logger) : IFileOperations
{
    private const int PageSize = 50;

    /// <summary>After this time an upload asks again whether the record is still allowed.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);

    public async Task<FilePage> ListAsync(CallState call, FilesDefinition files, FileListInput input, CancellationToken cancellationToken)
    {
        var marker = await settings.MarkerAsync(call.Site, cancellationToken);
        var allowed = await DecideAsync(call, files, FileActions.List, null, cancellationToken);
        var query = FetchQuery.From(DataRules.Notes).Select([.. NoteColumns.Reads])
            .Where("isdocument", Comparison.Equal, true).Where("notetext", Comparison.StartsWith, marker).OrderBy("createdon", descending: true);
        var page = await dataverse.QueryAsync(call, await OfRecordAsync(call, allowed.Access!, cancellationToken), ListRules, query, new PageRequest(input.Page, PageSize), cancellationToken);
        var notes = new List<Note>(page.Items.Count);
        foreach (var row in page.Items)
        {
            if (Note.TryRead(row, RecordOf(call), marker, call, out var note)) notes.Add(note);
        }

        var placeholders = notes.RemoveAll(note => note.IsPlaceholder);
        if (placeholders > 0) LogPlaceholders(logger, placeholders, call.Name, call.Reference);
        return new FilePage([.. notes.Select(note => note.Info)], page.NextToken);
    }

    public async Task<OutgoingFile> DownloadAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken)
    {
        var (row, note) = await FindAsync(call, files, FileActions.Download, input.FileId, cancellationToken);
        return new OutgoingFile(note.Info.Name, note.Info.ContentType, await dataverse.OpenNoteFileAsync(call, row, cancellationToken));
    }

    public async Task<FileInfo> UploadAsync(CallState call, FilesDefinition files, CancellationToken cancellationToken)
    {
        var file = call.File;
        var marker = await settings.MarkerAsync(call.Site, cancellationToken);
        var maxBytes = await CheckAsync(call, file, cancellationToken);
        var now = time.GetUtcNow();
        // Nothing of it comes from the page. The ID does not either, because Dataverse would overwrite a note that has it.
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["subject"] = Note.Subject(call, await AuthorAsync(call, cancellationToken), now),
            ["notetext"] = marker,
            ["filename"] = file.Name,
            ["mimetype"] = file.ContentType,
            ["isdocument"] = true,
        };
        var create = await CheckCreateAsync(call, files, values, cancellationToken);
        await using var opened = await file.OpenReadAsync(cancellationToken);
        var content = new NoteContent(opened, maxBytes);
        await access.ReportingAsync(call, create.Table, create.Id, null, () => dataverse.CreateNoteFileAsync(
            call,
            create,
            content,
            async token =>
            {
                if (await RenewAsync(call, token)) await CheckCreateAsync(call, files, values, token);
            },
            cancellationToken));
        // Dataverse stores whole seconds.
        return Note.ToInfo(create.Id, file.Name, content.Size, DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()), call.Originator.ContactId is not null);
    }

    public async Task<FileInfo> ReplaceAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken)
    {
        var file = call.File;
        var maxBytes = await CheckAsync(call, file, cancellationToken);
        var (row, note) = await FindMineAsync(call, files, FileActions.Replace, input.FileId, cancellationToken);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal) { ["filename"] = file.Name, ["mimetype"] = file.ContentType };
        // With the portal's permissions on notes, the check of the update asks this itself.
        if (!files.NotesByPortal) await access.CheckStampAsync(call, files.Notes[FileActions.Replace], DataRules.Notes, cancellationToken);
        var update = files.NotesByPortal
            ? await access.CheckUpdateAsync(call, files.Notes[FileActions.Replace], row, values, cancellationToken)
            : new CheckedUpdate(row, await StampedAsync(call, values, creating: false, cancellationToken));
        await using var opened = await file.OpenReadAsync(cancellationToken);
        var content = new NoteContent(opened, maxBytes);
        await access.ReportingAsync(call, row.Table, row.Id, [.. update.Values.Keys], () => dataverse.ReplaceNoteFileAsync(
            call,
            update,
            content,
            async token =>
            {
                await RenewAsync(call, token);
                var (current, _) = await FindMineAsync(call, files, FileActions.Replace, input.FileId, token);
                // Dataverse does not compare versions here.
                if (current.ETag != update.Row.ETag) throw new PortaqorException(ErrorCode.Conflict, "The file was changed while the new one was sent.");
            },
            cancellationToken));
        return Note.ToInfo(note.Id, file.Name, content.Size, note.CreatedOn, isMine: true);
    }

    public async Task DeleteAsync(CallState call, FilesDefinition files, FileInput input, CancellationToken cancellationToken)
    {
        var (row, _) = await FindMineAsync(call, files, FileActions.Delete, input.FileId, cancellationToken);
        if (files.NotesByPortal)
        {
            // This reads the note again, so it is judged again.
            row = await access.CheckDeleteAsync(call, files.Notes[FileActions.Delete], row, cancellationToken);
            if (!Read(call, row, await settings.MarkerAsync(call.Site, cancellationToken)).IsMine) throw NotTheCreator();
        }

        await access.ReportingAsync(call, row.Table, row.Id, null, () => dataverse.DeleteAsync(call, row, cancellationToken));
    }

    /// <summary>Only the query needs them. The decision was made with the rule of the registration.</summary>
    private static DataRules ListRules { get; } = new()
    {
        Label = "the files of a record", Rule = Rule.SignedIn(), Target = TargetKind.List, Table = DataRules.Notes, Reads = NoteColumns.Reads, Named = Privilege.Read,
    };

    /// <summary>The pipeline has checked it before the operation began.</summary>
    private static RowReference RecordOf(CallState call) => new(call.Row!.Table, call.Row.Id);

    private static PortaqorException NotTheCreator() => new(ErrorCode.Denied, "Only the contact who uploaded a file can change it.");

    private async Task<(CheckedRow Row, Note Note)> FindMineAsync(CallState call, FilesDefinition files, FileActions action, Guid noteId, CancellationToken cancellationToken)
    {
        var found = await FindAsync(call, files, action, noteId, cancellationToken);
        return found.Note.IsMine ? found : throw NotTheCreator();
    }

    private async Task<(CheckedRow Row, Note Note)> FindAsync(CallState call, FilesDefinition files, FileActions action, Guid noteId, CancellationToken cancellationToken)
    {
        var marker = await settings.MarkerAsync(call.Site, cancellationToken);
        var allowed = await DecideAsync(call, files, action, noteId, cancellationToken);
        // With the portal's permissions the decision was about the note itself and has read it.
        var row = allowed.Row ?? await dataverse.FindAsync(call, await OfRecordAsync(call, allowed.Access!, cancellationToken), DataRules.Notes, noteId, NoteColumns.Reads, cancellationToken)
            ?? throw new PortaqorException(ErrorCode.Denied, "The record has no such file.");
        var note = Read(call, row, marker);
        if (!note.IsPlaceholder) return (row, note);
        LogPlaceholders(logger, 1, call.Name, call.Reference);
        throw new PortaqorException(ErrorCode.Denied, "The file is in Azure Blob Storage.");
    }

    private static Note Read(CallState call, CheckedRow row, string marker) =>
        Note.TryRead(row.Values, RecordOf(call), marker, call, out var note) ? note : throw new PortaqorException(ErrorCode.Denied, "The note is internal, private or belongs to another record.");

    /// <summary>
    /// Asks the rule for notes: about the notes when the portal's permissions decide, else about the record.
    /// </summary>
    /// <returns>Access to notes, and the note when the decision has read it.</returns>
    private async Task<(RowAccess? Access, CheckedRow? Row)> DecideAsync(CallState call, FilesDefinition files, FileActions action, Guid? noteId, CancellationToken cancellationToken)
    {
        var decision = await access.DecideAsync(
            new AccessRequest
            {
                Call = call, Rules = files.Notes[action], RecordId = files.NotesByPortal ? noteId : call.Row!.Id, MaxAge = call.Definition!.MaxDecisionAge,
            },
            cancellationToken);
        if (!decision.IsAllowed) throw new PortaqorException(ErrorCode.Denied, $"The rule for notes refuses: {decision.Reason}");
        return files.NotesByPortal ? (decision.Access, decision.Row) : (new RowAccess.Application(RowPredicate.Everything), null);
    }

    /// <summary>Only files of the record. Its table is asked for as well, because an ID alone does not name a row.</summary>
    private async Task<RowAccess> OfRecordAsync(CallState call, RowAccess allowed, CancellationToken cancellationToken)
    {
        var record = RecordOf(call);
        var table = await catalog.FindAsync(call.Site.Environment, record.Table, cancellationToken) ?? throw new InvalidOperationException($"The table '{record.Table}' does not exist.");
        var ofRecord = RowPredicate.AllOf(
            RowPredicate.Equal("isdocument", true), RowPredicate.Equal("objectid", record.Id),
            RowPredicate.Related(record.Table, table.PrimaryKey, "objectid", RowPredicate.Equal(table.PrimaryKey, record.Id)));
        return allowed switch
        {
            RowAccess.Filtered filtered => filtered.And(ofRecord),
            _ => allowed,
        };
    }

    private async Task<CheckedCreate> CheckCreateAsync(CallState call, FilesDefinition files, Dictionary<string, object?> values, CancellationToken cancellationToken)
    {
        if (files.NotesByPortal)
        {
            var answers = await access.CheckCreatesAsync(call, files.Notes[FileActions.Upload], [values], cancellationToken);
            return answers[0].Create ?? throw answers[0].Refusal!;
        }

        var (allowed, _) = await DecideAsync(call, files, FileActions.Upload, null, cancellationToken);
        var all = await StampedAsync(call, values, creating: true, cancellationToken);
        all["objectid"] = RecordOf(call);
        return new CheckedCreate(DataRules.Notes, Guid.CreateVersion7(), all, allowed!);
    }

    private async Task<Dictionary<string, object?>> StampedAsync(CallState call, Dictionary<string, object?> values, bool creating, CancellationToken cancellationToken)
    {
        var all = new Dictionary<string, object?>(values, StringComparer.Ordinal);
        if (!registrations.Stamps.TryGetValue(DataRules.Notes, out var stamp)) return all;
        var table = await catalog.FindAsync(call.Site.Environment, DataRules.Notes, cancellationToken) ?? throw new InvalidOperationException("The table of notes does not exist.");
        foreach (var (name, value) in OriginatorStamp.For(stamp, table, call, creating)) all[name] = value;
        return all;
    }

    /// <summary>What Dataverse would refuse, before the first byte is sent.</summary>
    /// <returns>The largest file that the environment takes.</returns>
    private async Task<long> CheckAsync(CallState call, IncomingFile file, CancellationToken cancellationToken)
    {
        if (Note.IsPlaceholderName(file.Name)) throw new PortaqorException(ErrorCode.WrongType, "The portal would take this name for a file in Azure Blob Storage.");
        var limits = await settings.LimitsAsync(call.Site.Environment, cancellationToken);
        return limits.Problem(FileNames.Extension(file.Name)) is { } problem ? throw new PortaqorException(ErrorCode.WrongType, problem) : limits.MaxBytes;
    }

    /// <summary>Asks for the record again when the upload has taken long.</summary>
    /// <returns>Whether it did.</returns>
    private async Task<bool> RenewAsync(CallState call, CancellationToken cancellationToken)
    {
        if (time.GetElapsedTime(call.Row!.CheckedAt) <= FreshFor) return false;
        call.Renew(await access.DecideAsync(AccessRequest.For(call, call.Definition!, call.Input!), cancellationToken));
        return true;
    }

    private async Task<string> AuthorAsync(CallState call, CancellationToken cancellationToken)
    {
        if (call.Originator.ContactId is not { } contact) return OriginatorText.Of(call);
        var query = FetchQuery.From("contact").Select("fullname").Where("contactid", Comparison.Equal, contact);
        return await application.QueryAsync(call.Site.Environment, query, DataversePurpose.Pages, cancellationToken) is [var only]
            ? only.Get<string>("fullname") ?? ""
            : throw new PortaqorException(ErrorCode.Denied, "The contact does not exist any more.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} files in Azure Blob Storage were left out, because Portaqor cannot read them: {Work}. Reference {Reference}")]
    private static partial void LogPlaceholders(ILogger logger, int count, string work, string reference);
}
