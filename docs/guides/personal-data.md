# Personal data

Use the Dataverse contact GUID to find records across the sites in one environment. With several Dataverse
environments, add `--dataverse-environment <name>` to each command. Set the .NET environment separately with
`DOTNET_ENVIRONMENT`. The commands reject `--environment`.

## Export a contact's data

```bash
<your host> contact export <contact id> > contact.json
```

Protect the exported JSON. It can contain job inputs, results, messages and log entries. It includes
temporary file metadata only. Remove the export when you no longer need it.

## Erase a contact's data

Check the environment and contact ID before running this command. It cancels unfinished jobs, deletes
temporary files and removes the contact's stored data. Audit entries remain with identifying fields cleared.

```bash
<your host> contact erase <contact id>
```

If jobs are still running or files are in use after an hour, run the command again later. Cancelling the
command does not undo job cancellations.

Neither command searches for mentions in another person's job or covers Dataverse, backups or telemetry.

## What Portaqor stores

| Stored | Personal data in it |
| --- | --- |
| Jobs and steps | Contact ID, and what your input, result and messages say |
| Audit, failed calls, logs of the staff page | Contact IDs |
| Incoming events | The declared fields of the body |
| Webhooks, shared state, page events | Your messages and values, contact IDs |
| Temporary files | The file, at most 24 hours |
| Staff sessions | Name and Entra object ID of staff |

Keep names, email addresses and free text out of job inputs when an ID is enough. Set how long data stays with the
[retention settings](../contracts.md#database-limits-and-retention). Only include fields in `Logs` when needed, because
[detailed logging](operations.md#logs-and-the-reference-number) writes them.
