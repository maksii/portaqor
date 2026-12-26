# Files

Pages list, upload and download the notes of a row, and jobs take an uploaded file. Attachments stay in Dataverse.

## Attachments of a row

Register [`p.Files`](../contracts.md#files), then set up:

1. Enable notes on the table.
2. In Power Pages, add a table permission for notes with the rights that
   [each file action needs](permissions.md#table-permission-rights). Append and Append To on both the note and the row are
   right on every site; with standard authorization an upload needs only Append To on the note and Append on the row.
3. Give the application users rights on notes (`annotation`) in your role.

Contacts see only notes that start with the marker of the site setting `KnowledgeManagement/NotesFilter`, `*WEB*` by
default. Portaqor adds it to uploads, and refuses all file actions when it cannot read the setting.

- A note marked `*PRIVATE*` is visible to its creator only.
- Only the creator replaces or deletes a file. The creator is a tag in the note's subject, so whoever can edit subjects in
  the portal can change it.
- Files that the portal keeps in Azure Blob Storage are not offered.
- Never show the content of a download inside your page.

Dataverse takes 5 MB by default, which is 3.75 MB of a file. An administrator can raise the maximum file size for
attachments to 128 MB.

## Tell other pages

A file operation tells no page about the change. Add an operation that does, and call it after each change:

```csharp
p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());

p.Operation<FilesChanged, None>("case.announce-files")
    .OnRecord("smp_case", input => input.RecordId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
    {
        await context.Live.ChangedAsync("case", input.RecordId, cancel);
        return None.Value;
    });

public sealed record FilesChanged(Guid RecordId);
```

The [browser client](../../src/client/README.md#files-of-a-record) has the page.

## Files for jobs

A job with `AcceptsFile` keeps the upload in PostgreSQL, or in your `ITemporaryFileStore`, at most 25 MB by default. The
file is deleted when the job ends, and after 24 hours at the latest. After a database crash or failover, upload it again.

Portaqor scans and unpacks nothing. Register an `IFileScanner` and set `Files:RequireScanner` to scan every upload, and
limit the unpacked size of a ZIP or Office file that your code opens. See the [size limits](../contracts.md#workers-live-updates-and-files).
