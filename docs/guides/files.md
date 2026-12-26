# Files

Choose where the file belongs before you register an upload.

| Purpose | Registration | Storage |
| --- | --- | --- |
| Attach a document to a row | [`p.Files`](#attachments-of-a-row) | The document stays in a Dataverse note |
| Process an upload, such as a CSV import | [`AcceptsFile`](#files-for-jobs) on a job | Temporary storage until the job ends or the file expires |

## Attachments of a row

1. Enable notes on the table and grant the Dataverse application users access to `annotation` in their role.
2. In Power Pages, grant [permissions for each action](permissions.md#table-permission-rights) on the row
   and its notes. For an upload on a Standard site, grant Read and Append on the row and Create and Append To
   on the note. Enhanced sites require both Append and Append To on **both** records in addition to Read
   on the row and Create on the note.
3. Register [`p.Files`](../contracts.md#files). Choose which actions, extensions and file sizes to allow.
   The example registers `case.files`, which gives the page operations such as `case.files.list` and
   `case.files.upload`.

Contacts can see only notes whose text starts with the marker in `KnowledgeManagement/NotesFilter`
(`*WEB*` by default). Portaqor adds the marker on upload. If it cannot read the setting, it refuses all
file actions.

- A note marked `*PRIVATE*` is visible to its creator only.
- Only the creator can replace or delete a file. The creator is a tag in the note's subject, so whoever can edit subjects in
  the portal can change it.
- The file list excludes attachments stored in Azure Blob Storage.
- Never show the content of a download inside your page.

Dataverse applies its size limit to the Base64-encoded attachment. The default 5 MB limit fits about
3.75 MB of file data. An administrator can raise the attachment limit to 128 MB.

## Tell other pages

File operations do not send live updates. To refresh other tabs, register a separate operation and call
it after a successful upload, replacement or deletion.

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

The [browser example](../../src/client/README.md#files-of-a-record) calls `case.announce-files` after upload.
If that call fails, the upload has still succeeded. Refresh the list before offering another upload.

## Files for jobs

Declare `AcceptsFile` on the job and read `context.File` in the handler. The [CSV example](../contracts.md#jobs)
imports rows in batches and saves a step for each batch.

By default Portaqor stores up to 25 MB per temporary file in unlogged PostgreSQL tables. A database crash
or failover loses those uploads. Start a new job with a fresh upload. You can supply an `ITemporaryFileStore`
instead. Portaqor deletes temporary files when the job ends or after 24 hours, whichever comes first.

## Check uploads

Portaqor checks extensions and, for common types, the first bytes. To scan every upload, register an
`IFileScanner` and set `Files:RequireScanner` to `true` so the host refuses to start without it. Portaqor
does no malware scanning on its own. If your code opens ZIP or Office files, limit the unpacked size too.
See [file limits and scan timeout](../contracts.md#workers-live-updates-and-files).
