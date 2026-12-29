# How it works

A Power Pages page calls a named operation in your .NET backend. Portaqor checks the contact's identity
and applies the operation's access rule. Your .NET handler can call an external API, work with Dataverse
or do both. You write the business rules and choose exactly what the page receives.

## Calling an external service

For a [contact-specific request](guides/implicit-grant.md#call-an-external-service), the handler can use
the verified contact ID without reading a business record. For an [order price](guides/integrations.md#read-an-order-price),
the handler can first require permission to read the Dataverse order and check the account's pricing policy.

The portal token identifies the contact to your backend. Your backend uses its own credentials to call
the [registered service](contracts.md#services). The page cannot choose a destination URL or issue a
Dataverse query through Portaqor. It receives the result type defined by your operation.

The host still needs Dataverse for portal checks and PostgreSQL to track work across requests.

<a id="the-way-of-a-call"></a>

## How a request reaches your handler

Suppose a signed-in contact [edits a case](contracts.md#editing-and-deleting-a-case). The page sends the
case ID, the new values and the version the contact saw.

![A page sends a portal token. Portaqor checks the request, runs the handler against Dataverse and commits the result in PostgreSQL before replying.](images/request-pipeline.svg)

1. The page gets an [ID token from Power Pages](guides/implicit-grant.md) and sends it in the `Authorization` header.
2. Portaqor checks the origin, client version and token using only that site's public keys.
   A copied token can still work until it expires, 15 minutes by default.
3. Portaqor checks the request limits and body, then applies the operation's [authorization rule](#authorization).
4. A write requires an [idempotency key](contracts.md#repeated-requests). If the same request already
   succeeded, Portaqor can return the stored result without calling the handler again.
5. The handler updates Dataverse using the registered rows and columns. If the case version changed,
   the page gets `conflict` and can ask the contact to review the latest values.
6. Portaqor commits the result, audit entry, live updates, new jobs and outgoing webhooks together in PostgreSQL.
7. The page receives the result or an [error code](contracts.md#errors) with a reference staff can look up.

**Dataverse writes commit separately.** If the handler fails after a write may have reached Dataverse,
Portaqor can return `outcome_unknown`. It will not repeat that request. Check the current record before
deciding whether to submit another change.

## Authorization

A token identifies the contact. Each operation, job, file action and live scope has a [rule](contracts.md#rules)
that decides what the caller may do.

| Rule | How it decides |
| --- | --- |
| Baseline | Applies the portal's web roles and table permissions |
| Access path | Follows [configured joins](contracts.md#access-paths) from the contact to the row |
| Custom | Runs your .NET evaluator |

With `Rule.All`, every rule must allow access. With `Rule.Advised`, your evaluator receives the result of a
permission, role or access path check. It can keep the original filters, deny access or make an independent
decision. Unsupported checks deny access before the evaluator runs.

Set each portal's permission model to `Standard` or `Enhanced`. If the value differs from the site record in
Dataverse, Portaqor refuses baseline operations for that portal. Enhanced sites also require Power Pages
record filters. See [who enforces each check](guides/permissions.md#the-permission-model).

Portaqor [caches roles, permissions and positive record checks](guides/permissions.md#how-long-permissions-last) for 60 seconds by default. The portal itself can take up to 15 minutes
to apply a change. Declare the columns each operation can use. Portaqor does not apply the portal's column
permissions.

For [your own route](contracts.md#verify-a-portal-identity), inject `IPortalIdentityVerifier` to verify identity.
Your endpoint must authorize the request and check the contact's status if your decision depends on it.

## Jobs

A [job](guides/jobs.md) runs after the page closes. PostgreSQL saves it in the transaction that records the
request result. If a worker stops, another can take over once the lease expires, after about a minute.

A worker can run the handler more than once. Save changes in named steps so a retry skips completed work.
Portaqor checks access before each attempt and about every 30 seconds during execution. When a visitor
or contact starts a public job, its one-use challenge runs only at the start. Schedules and incoming
callers still undergo the regular checks.

- [Schedules](guides/jobs.md#schedule-a-job) queue at most one job per due time. A handler can read that
  time, the number of earlier runs skipped and whether staff started the job manually.
- [Incoming events](guides/integrations.md) use the same workers. Plug-ins, Power Automate and other
  services can call registered endpoints. Dataverse can send row changes or unbound custom API calls.
  A `202` response confirms receipt. Check the job for the outcome.
- [Staff](guides/operations.md#follow-a-job) can find a job and its audit by ID. A retry keeps completed
  steps. If you allow resubmission, Portaqor checks the original contact's access again and links a new
  job to the original. Every change can happen again.

## Live updates

The [browser client](guides/live-updates.md) shares a stream among subscriptions in a tab. When a row
changes, the page reads it again with the contact's permissions. A page can also tell other contacts
following the same row that someone opened it, excluding every tab of the sender.

The default connection uses HTTP streaming with a polling fallback. With [SignalR](guides/signalr.md),
the browser opens a WebSocket to the host. The host can serve the hub locally or relay the connection to
Azure SignalR Service. Both paths run the same subscription and event checks.

A default maintenance broadcast reaches every authorized stream on the selected sites, including visitors following
a job. Use only public information in these messages.

For private notices, a handler can select contacts and web roles together and restrict them to a particular
scope and key. By default each matching stream gets one copy per send even if several roles match. A reconnect
can replay a message, so give each business event a stable ID.

For a [notification in one active tab](guides/live-updates.md#notify-one-active-tab), PostgreSQL stores the
message and its audience. The stream carries only a hint to check for work. A focused tab requests matching
notifications with the contact's current permissions. A database lease lets instances agree which tab can
handle each notification for that contact on that site. If the tab disappears before acknowledging it,
another tab can claim it after the lease expires.

[Presence](guides/presence.md) counts distinct signed-in contacts following an opted-in scope across
instances, and can show since when each is there and what they do. Give the editor its own scope so that seeing a case in a list does not count as opening it.
Presence is an estimate based on authorized subscriptions. It never grants access or locks a record.

The stream carries a position for reconnecting. If the client cannot recover missed events, it receives
`reset` and should reread the current state. Portaqor rechecks access about every 30 seconds by default.
Use HTTP/2 in production.

## Files

[Attachments](guides/files.md) stay in Dataverse notes. Portaqor keeps no permanent copy. Access to a row
alone does not expose all its notes. Only notes starting with the site's marker (`*WEB*` by default)
qualify. Only the creator can see a note marked `*PRIVATE*`, replace an attachment or delete it.

By default, job uploads stay in unlogged PostgreSQL tables for at most 24 hours. A database crash or
failover loses those files and their jobs fail. Exclude file data from [dumps](guides/backup-and-restore.md)
with `--no-unlogged-table-data`. Limit the unpacked size if your code opens a ZIP or Office file.

## What is stored where

| Where | What |
| --- | --- |
| Dataverse | Business records, contacts, roles, permissions and notes |
| PostgreSQL, schema `portaqor` | Jobs, events, notifications and their delivery records, short-lived presence records, request keys, audit, denied and failed calls, temporary files and Data Protection keys |
| Instance memory | Cached roles, permissions and positive record checks |

[Retention periods](contracts.md#database-limits-and-retention) are configurable. The audit uses contact
IDs instead of names. See [personal data](guides/personal-data.md) for export and erasure.

## Several instances

Instances share one PostgreSQL 16 or later database. They need no sticky sessions, Redis or message broker.
Each instance counts signed-in calls separately. Public registration limits apply across instances.

Each environment limits concurrent Dataverse requests and shares that capacity among portals. Outside
`Development`, the service refuses to start if a Dataverse application user is a System Administrator.

If PostgreSQL is unavailable, signed-in contacts can still call read-only operations without required audit.
Other calls return 503. See [operating the service](guides/operations.md#when-something-is-down).
