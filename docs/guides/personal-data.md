# Personal data

Export or erase what Portaqor stores about a contact:

```bash
<your host> contact export <contact id> > contact.json
<your host> contact erase <contact id>
```

With several Dataverse environments, add `--dataverse-environment <name>`. Set the .NET environment with
`DOTNET_ENVIRONMENT`; `--environment` is refused.

`erase` cancels the contact's jobs and deletes their files and data. The audit stays, without the person. It does not find
a person who is only mentioned in somebody else's job, and it does not touch Dataverse, backups or telemetry.

| Stored | Personal data in it |
| --- | --- |
| Jobs and steps | Contact ID, and what your input, result and messages say |
| Audit, failed calls, logs of the staff page | Contact IDs |
| Incoming events | The declared fields of the body |
| Webhooks, shared state, page events | Your messages and values, contact IDs |
| Temporary files | The file, at most 24 hours |
| Staff sessions | Name and Entra object ID of staff |

Keep names, email addresses and free text out of job inputs when an ID is enough. Set how long data stays with the
[retention settings](../contracts.md#database-limits-and-retention). Name input fields with `Logs` only when needed, since
[detailed logging](operations.md#logs-and-the-reference-number) writes them.
