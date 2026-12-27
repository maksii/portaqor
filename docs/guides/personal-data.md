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

The `presence` section lists that contact's stored [live subscriptions](presence.md), grouped by site, scope
and key with their latest expiry. For audience messages the sender can see the topic, subject and message
body. Explicitly addressed contacts see only the site, event kind and time. An address alone does not mean
the contact could follow the scope or received the message. Exports omit recipient lists and role names.

## Erase a contact's data

Check the environment and contact ID before running this command. It cancels unfinished jobs, deletes
temporary files and removes the contact's stored data. Audit entries remain with identifying fields cleared.

```bash
<your host> contact erase <contact id>
```

If jobs are still running or files are in use after an hour, run the command again later. Cancelling the
command does not undo job cancellations.

Disable access before erasure. An open, authorized stream can renew its presence until the next access
check. Erasure deletes that contact's presence in the selected environment and removes queued live events
addressed to the contact by ID. Removing one such event also removes it from replay for its other recipients.

Neither command searches for mentions in another person's job or covers Dataverse, backups or telemetry.

## What Portaqor stores

| Stored | Personal data in it |
| --- | --- |
| Jobs and steps | Contact ID, and what your input, result and messages say |
| Audit, failed calls, logs of the staff page | Contact IDs |
| Incoming events | The declared fields of the body |
| Webhooks, shared state, page events | Your messages and values, contact IDs, targeted web roles |
| [Live presence](presence.md) (opt-in) | Site, scope, key, contact ID, instance ID and expiry. A grant lasts at most 30 seconds. Expired records are swept in batches every 10 seconds |
| Temporary files | The file, at most 24 hours |
| Staff sessions | Name and Entra object ID of staff |

Keep names, email addresses and free text out of job inputs when an ID is enough. Set how long data stays with the
[retention settings](../contracts.md#database-limits-and-retention). Only include fields in `Logs` when needed, because
[detailed logging](operations.md#logs-and-the-reference-number) writes them.
