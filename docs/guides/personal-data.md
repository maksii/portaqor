# Personal data

Use the Dataverse contact GUID to find records across the sites in one environment. With several Dataverse
environments, add `--dataverse-environment <name>` to each command. Set the .NET environment separately with
`DOTNET_ENVIRONMENT`. The commands reject `--environment`.

## Choose policies for your application

Decide which data a feature needs, who may see it, and how long it may stay. Start with the host's limits.
Use each registration to make a narrower choice. Where an option permits a choice at run time, enforce it
on the server. A browser preference controls what that page does. A different page can send its own requests.

| Decision | Where to make it |
| --- | --- |
| Should new participants see earlier messages? | [Choose per room](presence.md#choose-who-sees-earlier-messages) with `ConversationHistory.SinceJoin` (default) or `Retained`. Set the audience, limits, end permission and unread tracking there too. Return null from the selector to refuse a key. |
| Which visits may the server identify later? | [Choose per room](presence.md#keep-consent-and-end-a-conversation-from-the-host). Enable `ResolveAuthors` for senders or `ResolveParticipants` for all members. Both are off by default. Choose whether to keep the last ender and how long to retry callbacks separately. |
| May pages learn who is present? | [Register presence](presence.md) separately from contact IDs, arrival announcements and detail changes. Set the delay for departures and whether background polls extend a visit. Limit or disable the [contact card cache](../contracts.md#names-of-contacts). |
| Who receives a hint? Can it arrive later? | [Choose per message](live-updates.md) whether to require named recipients, permit replay or deliver in one active tab. Use `KeptFor` to shorten its lifetime. Withdrawal cannot recall a message already delivered. |
| Does shared data belong in backups? | [Choose storage](#shared-state-and-backups) per value type. Use server-only state for data pages should never see. Require an audience, silence change hints or tie expiry to presence. A write can set an earlier deadline. |
| Should a child permission's stored roles further restrict access? | [Choose per site](permissions.md#web-roles-on-child-permissions). Children inherit the root's roles by default. Set `RequireChildPermissionRoles` to also require a matching role on each child that lists roles. |
| How recent must permission checks be? | Set [host limits](permissions.md) and reduce the age per operation, job or scope. Set `MaxRecordAge` to zero when every call must look up the record. Configure stream rechecks separately. |
| Is the result safe to repeat? | [Omit or expire responses](#results-of-operations) across the host, per registration or for a sensitive call. Limit [audit notes](#audit-notes) separately. Duplicate protection and the audit record remain. |
| What happens when two requests compete? | [Choose per job](jobs.md) how to handle a second start on the same key. Set whether exclusive work waits or fails when busy, which input waits release the key and whether cleanup may overlap later work. |
| Who sees a job and its outcome? | Choose [job visibility, progress data and notices](jobs.md) per job. Limit identity disclosure and choose which outcomes trigger cleanup or a notice. [Discard job data](#data-of-jobs) on separate success and failure schedules. |
| How should a dependency failure be handled? | Set [job retry delays](jobs.md), service retry and sign-in policies, [file inspection](files.md) and failure disclosure on the registrations that need them. |
| What may a browser keep? | In the [client](../../src/client/README.md), choose storage for job handles and queued writes separately. Control identity hints between tabs, job name visibility before sign-in, view restoration, activity, live transport and hidden-page behavior. |
| How long may a page wait? | [Set a total deadline](upgrade.md#page-behaviour-changes) for calls, limit individual attempts and choose when to display a slow-response warning. |
| What may staff see and change? | In [configuration](../contracts.md#configuration), limit viewer pages, staff actions, data lists and exports. Choose diagnostic detail, session limits and retention for each category of recorded data. |
| What may a test record? | [Filter or cap test history](testing.md) independently for each simulated service. Use a zero limit to disable capture and choose the test host's log level and log limit. |

Keep the same server policies on all instances serving a site. Follow the [upgrade guide](upgrade.md#check-compatibility)
before tightening a policy on an existing installation. Test both a permitted request and a denied request,
including a repeat on a second instance.

## Export a contact's data

```bash
<your host> contact export <contact id> > contact.json
```

Protect the exported JSON. It can contain job inputs, results, messages and log entries. It includes
temporary file metadata only. Remove the export when you no longer need it.

The `presence` section lists that contact's stored [live subscriptions](presence.md), grouped by site, scope
and key with their arrival and latest expiry, and `presenceDetails` what their open pages [say about them](presence.md#show-who-does-what). For audience messages the sender can see the topic, subject and message
body. Explicitly addressed contacts see only the site, event kind and time. An address alone does not mean
the contact could follow the scope or received the message. Exports omit recipient lists and role names.
When a sender can withdraw a direct message, their export includes the sent body and hides the other
contact's address. Erasing the sender removes that event from replay too.

For [notifications in one active tab](live-updates.md#notify-one-active-tab), `notifications` includes the
sender's message type, scope, key, payload, site and time. A contact named in the audience, excluded
by ID or whose GUID appears in the scope key sees only the site and time for messages sent by someone else.
`notificationReceipts` lists the site, lease expiry and acknowledgement time for that contact.
The export omits lease IDs and the routing data stored in the payload of a `notice` event.
An acknowledgement records successful handling by a client. It cannot show that the contact read
the message.

## Erase a contact's data

Check the environment and contact ID before running this command. It cancels unfinished jobs, deletes
temporary files and removes the contact's stored data. Audit entries remain with identifying fields cleared.

```bash
<your host> contact erase <contact id>
```

If jobs are still running or files are in use after an hour, run the command again later. Cancelling the
command does not undo job cancellations.

Disable access before erasure. An open, authorized stream can renew its presence until the next access
check. Erasure deletes that contact's presence in the selected environment, which
[tells open pages](presence.md#keep-the-count-current) if the scope announces changes, and removes queued live events
addressed to the contact by ID. The details that a page has set are deleted too, and return only if the page is still open and sets or sends them again. Removing one such event also removes it from replay for its other recipients.

For retained notifications, erasure deletes the contact's receipts and removes the contact from
recipient lists. When other contacts or roles remain, they can still claim the notification even if
its `notice` event was removed. Erasure deletes the whole notification when the contact is the sole
target, the sender or the excluded contact, or when their GUID appears in the scope key.

Erasure removes the [names of the contact](../contracts.md#names-of-contacts) from the memory of every instance. A handler that asks again
reads them from Dataverse, so erase or anonymize the contact there first.

Erasure deletes the [stored results](#results-of-operations) of the contact's own calls. A name that another person's
call returned stays in that person's stored results until they expire. Neither command searches for mentions in another
person's job or results, or covers Dataverse, backups or telemetry.

## What Portaqor stores

| Stored | Personal data in it |
| --- | --- |
| [Results of operations](#results-of-operations) | Contact ID, and what an operation that writes returned to the page. Kept for 24 hours by default |
| Jobs and steps | Contact ID, and what your input, result and messages say |
| Audit, failed calls, logs of the staff page | Contact IDs |
| Incoming events | The declared fields of the body |
| Webhooks, shared state, page events | Your messages and values, contact IDs, targeted web roles. The event of a job holds its step text and up to 1.5 KB of progress data for `Retention:StreamEvents`, 10 minutes by default |
| Notifications and receipts | Message, sender, site, scope and key, selected roles and contacts, exclusions and claim or acknowledgement details. Kept for 24 hours by default, including after acknowledgement |
| [Live presence](presence.md) (opt-in) | Site, scope, key, contact ID, instance ID, arrival and expiry, and the [details](presence.md#show-who-does-what) that you declare. A grant lasts at most 30 seconds, 32.5 if the scope announces changes without details, or 90 for a hidden tab that polls. Scopes with details, conversations or state tied to presence cap active leases at 30 seconds. A [conversation scope](presence.md#return-after-navigation) can keep the visit for up to five minutes after the last stream closes. Page details still expire within 30 seconds. Expired records no longer count and are deleted in batches after about a minute, or within seconds if the scope announces changes |
| [Conversation callbacks and identity](presence.md#keep-consent-and-end-a-conversation-from-the-host) | Optional unlogged visit-to-contact mappings expire with the room. When configured, prior end decisions and pending changes expire separately within one day. The host controls retention of any information it copies into its own systems |
| [Conversations](presence.md#talk-on-a-record) | Unlogged messages, site, key, viewer references, contact IDs and send receipts. `SinceJoin` keeps a starting sequence per visit. `TrackUnread = false` disables read marks. Excluded from contact exports. Erasing a participant or an invitee who has yet to join ends the conversation for everyone. A sweep removes expired conversations about every two seconds |
| Temporary files | The file, at most 24 hours |
| Staff sessions | Name and Entra object ID of staff, and the time of the last action |

Keep personal text out of live messages. Send a hint and let the page request the current text with its own permissions.
[Withdrawal and shorter retention](live-updates.md#send-and-withdraw-a-named-message) stop replay and new deliveries.
They cannot erase previous deliveries, PostgreSQL write-ahead logs or backups. Cleanup checks for expired events
every ten seconds. [Live-only messages](live-updates.md#choose-who-can-receive-a-message-later) also
use the event table to reach other instances. `WithoutReplay()` prevents retrieval by reconnecting or
polling pages and leaves the storage lifetime unchanged. Use `LiveProgressData(0)` to keep progress
data out of new jobs' events while retaining it on the job itself. Lower positive limits apply to the
compact JSON sent to the browser. The stored event can hold up to one and a half times that many
bytes because PostgreSQL adds spaces.

After `Retention:Notifications` or a shorter `KeptFor` elapses, claims and acknowledgements stop immediately.
Cleanup runs in batches every minute and deletes expired notifications with their receipts.

### PostgreSQL statement logs

Unlogged tables protect against replay from the write-ahead log. They do not hide values in statement logs.
With `log_statement = all` or `log_min_duration_statement = 0`, PostgreSQL can print the parameters of every
executed statement. Conversation entries and history stored as `bytea` can appear in full as reversible hexadecimal
text. This can happen on a send and, with earlier storage formats, on a read mark too. The same risk applies to
presence details, shared state, job input, operation results and other private data.

Set both [PostgreSQL parameter logging limits](https://www.postgresql.org/docs/16/runtime-config-logging.html#GUC-LOG-PARAMETER-MAX-LENGTH)
on every server and database used by the service, including failover targets. Check for overrides on the login role.

```ini
log_parameter_max_length = 0
log_parameter_max_length_on_error = 0
```

Keep `log_statement = none` and `log_min_duration_statement = -1` unless you need statement logs. Disabling just
these two leaves other paths such as sampling. Disable parameter logging in `auto_explain`, `pgaudit` and any
external proxies or tracing tools. Avoid SQL with values written into the statement itself. Restrict and expire
existing logs separately. Erasing a contact or ending a conversation cannot remove earlier log records.

Portaqor warns at startup about detected parameter logging. With `Portaqor:Database:RequirePrivateLogs=true`
it refuses new PostgreSQL connections unless both limits are zero and the checked extensions are safe.
This covers new physical connections including after password rotation. A live connection does not recheck on
each query. Reconnect after settings change. A transaction pooler can switch servers behind a connection,
so enforce these settings on every backend. Check server errors separately, since they can quote offending
values even with parameter logging disabled.

### Shared state and backups

Use [temporary shared state](live-updates.md#share-a-value-with-selected-viewers) for values that can disappear.
The default is durable. Expiry and `ClearAsync` remove current rows. They cannot recall copies already made.

| Where | Default (`durable: true`) | `durable: false` |
| --- | --- | --- |
| Primary | `portaqor.shared_state` | `portaqor.ephemeral_state`, an [unlogged table](https://www.postgresql.org/docs/16/sql-createtable.html) |
| Write-ahead log (WAL) and archives | Can contain the values | No value changes or samples of the value column |
| Physical backups with `pg_basebackup` | Can contain the values | Table definition only, no values |
| Streaming standbys | Replicate the values | No replication of the values |
| [`pg_dump`](https://www.postgresql.org/docs/16/app-pgdump.html) | Includes the values | Includes them on the primary unless you add `--no-unlogged-table-data`. A standby dump omits them |
| After a crash or failover | Recovered up to the recovery point | Empty. A clean restart of the primary keeps the rows |

In either mode the logged stream retains routing metadata, including the scope, key, state name, site,
sender and any audience. The page gets only the scope, key and state name. Server-only state emits no events.
Keep personal text out of keys. Disk snapshots and raw file copies can include unlogged data. Disable logging
of database parameter values. Avoid copying values to job inputs, messages or [stored results](#results-of-operations).

Contact export includes the author's values in either mode. A named recipient sees only the site and times
for another author's entry. Erasure deletes entries owned by the contact, those addressed solely
to them, and those with their GUID in the scope or entry key. It removes their ID from other audiences
and deletes entries that depend on their visit.

### Results of operations

If a page loses the connection during a write, it sends the call again and gets the first result. For this, Portaqor
stores the JSON result of every operation without `ReadOnly` in the table `portaqor.request_key`, up to 64 KB for each call,
and deletes it after `Retention:RequestKeys`. A repeated call checks the caller's permission again but returns
the result as it was, even if the caller's roles have changed since and the handler would now leave a value out.

Add `DiscardResult` when a result holds personal data or depends on roles.

```csharp
p.Operation<InviteKey, Invitation>("invitation.send")
    .OnRecord("smp_invitation", input => input.InvitationId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Reads("smp_name")
    .Writes("smp_senton")
    .DiscardResult()
    .Handle(async (context, _, cancel) =>
    {
        await context.Record.UpdateAsync(new { Smp_SentOn = DateTimeOffset.UtcNow }, cancel);
        return await context.Record.ReadAsync<Invitation>(cancel);
    });

public sealed record InviteKey(Guid InvitationId);
public sealed record Invitation(string Smp_Name);
```

Portaqor then stores only that the call succeeded. A repeated call does not run the handler again and gets
[`already_done`](../contracts.md#what-a-retry-returns). In the browser client `run` returns `undefined`, so read the record again.
Results that were stored before you added the option are no longer returned and expire as usual.

- `Files(…).DiscardResult()` does the same for uploads and replacements, whose results hold the file name.
- `p.DiscardResults()` makes this the default for the whole host, also for the [data of jobs](#data-of-jobs). Use `KeepResult()` for an operation whose page needs
  the first result, such as the ID of a new row. Empty results are always repeated.
- `<your host> check` lists the operations whose results are stored.

Use separate lifetimes for the response and for protection against a second execution. For example, leave
`Retention:RequestKeys` at one day, set `p.LimitResultRetention(TimeSpan.FromMinutes(10))` on the host and add
`.KeepResultFor(TimeSpan.FromMinutes(2))` to an operation or file registration. The page has two minutes from the
original claim to recover that answer. Later retries get `already_done` until the key expires. The first caller still
receives the original result, even if the operation itself took longer than two minutes.

- Both intervals must be at least one second and no longer than `Retention:RequestKeys`. The shorter interval wins.
  `KeepResultFor` opts a registration into keeping results even when the host uses `DiscardResults`.
- For a choice that depends on a particular request, call `context.DiscardResult()` inside the operation handler.
  This can only reduce what is stored. The server still checks authorization and refuses changed inputs and uploads.
- A response with a stored deadline stops being available for replay and contact export at that deadline. The request-key
  sweep clears expired responses in batches every ten seconds while the service is running. Existing backups
  follow their own retention schedule. A shorter setting restricts replay of earlier rows at once, but it does not
  rewrite their original deadlines.

### Audit notes

Call `p.LimitAuditNotes(0)` to suppress optional text from handlers across the host while keeping the audit record.
For example, set `p.LimitAuditNotes(5, 120)` and use `.LimitAuditNotes(2, 80)` on a sensitive job. Choose 0–20 notes
and 8–500 characters per note. The smaller of the two limits applies separately to the count and length.
Redaction runs before truncation. When notes are enabled, a final line counts any that did not fit.

### Data of jobs

A job keeps its input, result and messages for `Retention:Jobs`, 30 days by default, because pages and staff read them there.
Add `DiscardData` when they hold personal data.

```csharp
p.Job<LetterInput, Letter>("letter.write")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Reads("smp_title")
    .StartableByPages()
    .DiscardData()
    .Handle(async (context, input, cancel) =>
    {
        var row = await context.Record.ReadAsync<CaseName>(cancel);
        return new Letter($"Dear {input.Recipient}, your case {row.Smp_Title} is ready.");
    });

public sealed record LetterInput(Guid CaseId, string Recipient);
public sealed record CaseName(string Smp_Title);
public sealed record Letter(string Text);
```

Ten minutes after the job ends, Portaqor removes its input, the answers it waited for, result, progress, results of steps, failed items,
information that the page sent along, failure texts, and the log of the job on the staff page. After a failure it waits a day, so that staff can retry the job.
Change both times with `DiscardData(after, afterFailure)`. When a job has [work after its end](jobs.md#clean-up-after-the-end),
Portaqor keeps the job and its data until that work finishes, even if the retention period expires first.

- The job stays with its type, state, times, error code and reference until `Retention:Jobs` ends, and so does the ID of its contact.
- A page that reads the job later gets `"discarded": true` and no `result`. Let it read the record instead.
- Staff cannot retry the job or submit it again afterward. The staff page says so.
- `KeepData()` is the exception when the host calls `p.DiscardResults()`. `<your host> check` lists the jobs that keep their data.

### Reduce what is stored

Return IDs from a job and let an operation read the names.

Keep names, email addresses and free text out of job inputs when an ID is enough. Set how long data stays with the
[retention settings](../contracts.md#database-limits-and-retention). Only include fields in `Logs` when needed, because
[detailed logging](operations.md#logs-and-the-reference-number) writes them.

Use `Diagnostics:OmitNetwork` to leave even the network prefix out of refusal logs. Use `Diagnostics:OmitReasons`
when staff need failure codes and references without the error text. Both affect new entries only.
Set `Diagnostics:MaxDetailHours` to zero to disable detailed logging, including existing switches, or choose a shorter
limit for both the staff page and the command line. Review what application code logs separately. Staff audit reasons, existing history and external log stores
have their own lifecycle. Set `Retention:Logs` independently of `Retention:Problems` to remove database logs sooner.
Use `Retention:RefusalCounts` and `Retention:ScheduleRuns` for the separate histories of refusals and schedules.
