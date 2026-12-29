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

To refresh other tabs, register a [live scope](live-updates.md) for the record and add `AnnounceChanges` to
the file registration. The scope must cover the same table and every site where the file operations are available.

```csharp
p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());

p.Files("case.files", "smp_case")
    .Allow(Rule.Baseline())
    .Notes(Rule.Baseline())
    .Can(FileActions.All)
    .Accepts(10, ".pdf", ".png", ".txt")
    .AnnounceChanges("case");
```

Each successful upload, replacement or deletion sends one `changed` event for the case. Retrying the same request
with its original key sends no second event. Without `AnnounceChanges`, file operations send no events.

The [browser example](../../src/client/README.md#files-of-a-record) follows `case` with the record ID as the key.
The scope rule controls who learns that the record changed, including on shared sites. The event carries no file
details. Each page calls `case.files.list` again, which checks access to the case and its notes.

## Files for jobs

Declare `AcceptsFile` on the job and read `context.File` in the handler. The [CSV example](../contracts.md#jobs)
imports rows in batches and saves a step for each batch.

By default Portaqor stores up to 25 MB per temporary file in unlogged PostgreSQL tables. A database crash
or failover loses those uploads. Start a new job with a fresh upload. You can supply an `ITemporaryFileStore`
instead. Portaqor deletes temporary files when the job ends or after 24 hours, whichever comes first.
A job that has copied its file can [release it](../contracts.md#release-the-file-of-a-job) and then wait longer or outlive a failover.

## Check uploads

Portaqor checks extensions and, for common types, the first bytes. To scan every upload, register an
`IFileScanner` and set `Files:RequireScanner` to `true` so the host refuses to start without it. Portaqor
does no malware scanning on its own. If your code opens ZIP or Office files, limit the unpacked size too.
The scanner and the registration check each get up to `Files:Scan`. A scanner refusal returns 415. A scanner
error or timeout returns 503. In either case the registration check never runs. Honour the cancellation token
in both checks, because the host can stop waiting but cannot interrupt your code.

An operation, job or `Files` registration can set stricter requirements. For example, add
`.InspectFiles(new FileInspection { RequireScanner = true, CheckTimeout = TimeSpan.FromSeconds(5), HideCheckMessage = true })`.
The host now refuses to start without a scanner for this upload. The page receives a fixed refusal instead of your check's text.
Set `ScanTimeout` for the scanner and `CheckTimeout` for your check, each from one second to one hour.
The shorter of that time and `Files:Scan` applies to each. Registered scanners still inspect every upload.
Choose `.FailureDisclosure(FailureDisclosure.CodeOnly)` to omit field errors altogether.
See [file limits and scan timeout](../contracts.md#workers-live-updates-and-files).

The scanner sees the files of the whole host. To ask whether a file is the right one for a single operation, job or
`Files` registration, add a check there:

```csharp
p.Job<OrderImport, None>("order.import")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Write)
    .Allow(Rule.Baseline())
    .StartableByPages()
    .AcceptsFile(10, ".xml")
    .ChecksFile<OrderXml>()
    .Handle(async (context, input, cancel) =>
    {
        await using var content = await context.File.OpenReadAsync(cancel);
        using var answer = (await context.Service("erp").PostAsync("orders", new StreamContent(content), cancel)).EnsureAccepted("Send order");
        return None.Value;
    });

public sealed record OrderImport(Guid OrderId);

public sealed class OrderXml : IFileCheck
{
    public async Task<string?> FindProblemAsync(IncomingFile file, CancellationToken cancellationToken)
    {
        try
        {
            await using var content = await file.OpenReadAsync(cancellationToken);
            using var reader = System.Xml.XmlReader.Create(content, new() { Async = true });
            await reader.MoveToContentAsync();
            return reader.LocalName == "order" ? null : "This file is not an order.";
        }
        catch (System.Xml.XmlException)
        {
            return "This file is not XML.";
        }
    }
}
```

- The check runs after the scanner. The page gets the text with status 400 as the message of the field `file`, and no
  job, note or stored result exists. Write a fixed text, because it is also logged.
- It also applies when a handler starts the job with a file of its own call.
- The file waits in temporary storage until it is checked, so [its limits](../contracts.md#workers-live-updates-and-files) apply to operations too.
- An exception is `failed`, and more time than `Files:Scan` is `unavailable`. Nothing is accepted then.
- The class gets its dependencies from the services of the call.
