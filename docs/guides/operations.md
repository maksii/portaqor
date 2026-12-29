# Operations

For a failed call, start with the [reference number](#logs-and-the-reference-number).
For a stuck job, check its [timeline](#follow-a-job) before retrying it.
For an outage, check [dependencies](#health) and [what still works](#when-something-is-down).

## Health

| Address | Use it for |
| --- | --- |
| `/health/live` | Restart a process that stops responding |
| `/health/started` | Let a proxy or another container start. It returns 200 when the startup checks are done, or after the grace period although Dataverse does not answer |
| `/health/ready` | Route traffic when it returns 200. An API instance waits for its first live event position as well as startup checks. If one of several Dataverse environments does not respond, the host becomes ready for the others after the grace period by default |
| `/health/dependencies` | Monitor Dataverse, PostgreSQL and the staff sign-in certificate. Never use this check to trigger restarts |

Use [`Startup:GracePeriod`](../contracts.md#database-limits-and-retention) to shorten the default 90 seconds.
Set `Startup:RequireAllEnvironments` to `true` when a deployment must serve every environment before receiving traffic.
This keeps readiness at 503 while checks are open. The container start check still has its time limit.

While startup checks are open, `/health/dependencies` shows `checks` as `waiting`, with the name of the environment if
there are several. If they are still open at the end of the grace period, it answers 503. Calls to that environment get
`unavailable` until then. The host repeats the checks and logs the open reasons each time a round does not finish.

An API instance with `OnEnded` or `NotifyStarter` also waits until PostgreSQL knows which job types need work after
they end. The first request can then cancel a job without losing that work.

An instance that has not checked any environment cannot serve a call, so its `/health/ready` stays at 503. During a rollout, for
example with a wrong certificate, the balancer therefore keeps the old instances. The container is healthy all the same, and
the proxy of the [single-host setup](installation.md) starts, so pages get `unavailable` and try again. Read the open
reasons in the log or ask the host itself:

```bash
docker compose exec host bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "GET /health/dependencies HTTP/1.0\r\nHost: localhost\r\n\r\n" >&3 && cat <&3'
```

A ready instance can still have a dependency outage. Monitor [dependency health](../contracts.md#commands-and-health)
separately and alert on low database disk space. The health checks cannot detect a full disk.

## Logs and the reference number

When the backend returns an error, copy the reference (for example, `7KQ2-M4XD`) into **Find a reference** on
the staff page. Use it to find related jobs, audit entries and log messages. A browser error such as
[`network`](troubleshooting.md#a-page-gets-network) can occur before the request reaches Portaqor.

Enable log scopes to capture the reference, environment and site. Set `IncludeScopes` for OpenTelemetry.
For the console, use these settings.

```json
{ "Logging": { "Console": { "FormatterName": "simple", "FormatterOptions": { "IncludeScopes": true } } } }
```

You can enable detailed logging for one contact, operation or job on the staff page or with the
[host commands](../contracts.md#commands-and-health). In this example, use the ID returned by the first
command to stop logging before the two hours expire.

```bash
<your host> log detail contact <contact id> --hours 2
<your host> log detail end <id>
```

Set `Diagnostics:MaxDetailHours` to a number from 0 to 24 to limit the time for each switch. Zero disables detailed
logging, including switches that were already stored. Apply the same value to commands and all instances.

Detailed logging includes the input fields declared with `Logs`. For a Dataverse plug-in refusal
(`invalid`), look up the reference in the host logs. Even after secret redaction, Dataverse error messages
can contain personal data. Portaqor keeps them out of the staff journal. Restrict access to the host logs.

## The staff page

[Add the staff page to your host](installation.md#12-the-staff-page), then open `/admin` and sign in with
Entra ID. By default, both `Portaqor Viewer` and `Portaqor Admin` can inspect jobs and the dashboard. Only a
confirmed `Portaqor Admin` can make changes. Portaqor asks Dataverse for the role before every change, and at least
every five minutes while pages are opened. If Dataverse is down, staff can still look for up to an hour by default.

| Page | What it shows and does |
| --- | --- |
| [Overview](#read-the-dashboard) | Service health, traffic, queue delays and recommended checks |
| [Jobs](#follow-a-job) | Filter by state, type, time, site, contact, record, reference or job ID |
| Schedules | Next and last runs, with a mark when a run was missed or skipped because the last one still ran. An Admin can run one now |
| Problems, Find a reference | Denied and failed calls, open pages that lost a live scope, and everything with one reference. **Except codes** and **Except operations** leave out what you expect |
| Audit | Who did what. Filter by staff member, operation, record or time |
| Incoming events, Webhooks | What arrived and was sent. An Admin can pause or resume a receiver or send again |
| Temporary data | Temporary files, events for pages, and how many viewers and shared entries each live scope has. Viewers are signed-in contacts on pages that use [presence](presence.md) |
| Detailed logging | Switch it on and off |
| Staff sessions | Who is signed in. An Admin can end the sessions of a person |

On **Problems** and **Audit**, a bare name such as `case.archive` finds operations, jobs and staff actions with that
name, including work that is no longer registered. To narrow the list, use a full label such as `job case.archive`.
The same applies to **Except operations**.

After startup, check **Notices** on **Overview** for each instance. If work is paused, follow the
[recovery steps](backup-and-restore.md#after-a-restore) before releasing any group of jobs.

### Sessions, reasons and the audit

A session ends after `SessionLifetime`, eight hours after sign-in by default. With [`IdleTimeout`](../contracts.md#staff-page) it also ends that long after the
last action. The refresh of an open overview is no action. To remove somebody at once, take the role
away in Dataverse and then end the sessions of this person.

Dataverse confirms the role before every change. While it is unavailable, an administrator can still cancel jobs, pause receivers,
and end sessions or detailed logging. This needs a role that Dataverse confirmed within the last hour, and the
audit says how long ago that was. Everything else waits for Dataverse. To require a live role check for every
read and change, set both `RoleCache` and `OfflineRoleAge` to `00:00:00`.

For example, give viewers just the overview and job list and disable exports for everyone with these settings.
Apply them to each instance. Review the [page and action names](../contracts.md#staff-page) before deploying.

```ini
Portaqor__Admin__ViewerPages__0=overview
Portaqor__Admin__ViewerPages__1=jobs
Portaqor__Admin__DisabledActions__0=audit.export
Portaqor__Admin__DisabledActions__1=problem.export
```

To keep every staff action off, replace the two `DisabledActions` entries with `Portaqor__Admin__DisabledActions=*`.
Administrators can still read pages. Configure `DataLists` and `DataAdminsOnly` separately if you enable the data API.

Every change asks for an optional reason. Set [`RequireReason`](../contracts.md#staff-page) to make it required. The
audit holds the reason, sign-ins, sign-outs, refused sign-ins of known accounts, exports, and refused or failed
changes. It does not record which pages somebody opened, or what another tool read as [staff data](../contracts.md#staff-data).

The start of a job is an audit entry of its own that reads **Start accepted**. How the job ended is a later entry.

### Export a list

An Admin can export **Audit** and **Problems** as CSV or JSON with the current filters. A file has at most the newest
`ExportRows` rows (10,000 by default), and the page says when older ones match. Texts that a spreadsheet would run as a formula start with an apostrophe.
The file can hold personal data, so [store and delete it](personal-data.md) by your rules. For regular reads by another
tool, use the [staff data](../contracts.md#staff-data).

### Read the dashboard

On **Overview**, filter by environment or site. Follow the links under **What to check** to investigate
without changing anything.

- **Action needed** flags a failed dependency check, a named service whose last call failed in the last five minutes, also
  because its key or sign-in was refused,
  an unsupported job version or a paused webhook receiver.
- **Needs review** covers notices, paused work and warnings, such as an instance that ended without a clean stop in the
  last hour or a running job whose worker is gone. Notices about table permissions that no registration uses are in a closed list
  and do not count.

If ready jobs are waiting and all slots are busy, check [Dataverse limits](../performance.md#size-your-deployment) before adding workers.

For a 5xx in the last five minutes, select **Recent server errors** to open **Problems** and
[trace the reference](#logs-and-the-reference-number).

![Activity flow on api-1. Of 337 portal requests, six returned server errors. All 337 used Dataverse and external services, and 176 used PostgreSQL.](../images/overview-flow.webp)

If a job stalls, select **Compare instances** under **Connections** and check **Last seen** for each
worker. In the [desktop screenshot](../images/overview-desktop.webp) and
[mobile screenshot](../images/overview-mobile.webp) of the sample dashboard, `api-1` can reach Dataverse
while `worker-1` reports it unavailable.

| Measure | What it counts |
| --- | --- |
| Active contacts | Each signed-in contact with an open stream counts once per site and instance across tabs. A contact with pages on two instances counts twice. **Live connections** counts every stream, including visitors. |
| Activity flow | A request counts once on each branch where it spent time outside authorization. Highlights show traffic this minute. |
| Request history | Completed portal calls include event polls, notification requests and 4xx or 5xx responses. Totals and averages exclude event streams, disconnects and refusals before sign-in. |
| Job attempts | Completed attempts on all instances, including retries, incoming events and webhook deliveries. They count separately from requests. |
| Jobs | Running, queued and waiting jobs across instances. Queue wait starts when an attempt is due. |
| Refused requests | Refusals before sign-in and rejected incoming events across instances. The top 100 groups by site and reason cover the current UTC hour and the previous 23 hours. |

Contacts, streams, requests and job attempts are totals of all instances. Each instance reports its counts every 15
seconds and when it stops. **Instances** shows the share of each, with the version of your application and of Portaqor.
Instances older than 1.1.2 report nothing, so totals are too low during that upgrade.

Flow and history cover up to 30 minutes. The first and current minutes can be partial.
Use [metrics and alerts](#metrics-and-alerts) for longer trends across instances.

**Capacity** covers all sites. Streams show the fullest instance. Worker slots, file slots and database size span the
deployment. Dependency checks cover all environments. Instances report about every 15 seconds and reuse
dashboard queries and checks for up to five seconds.

With JavaScript, the visible page refreshes every 10 seconds. Updates go **On hold** while you select text,
focus a dashboard link or read **Minute breakdown**. Use **Pause updates** to freeze the view and
**Refresh now** for one update. **Stale** means a refresh failed. Check the **Updated** time.
**Session ended** clears the figures.

### Find out why a live page stopped

When a page loses a live scope, **Problems** has an entry for its contact and record with the rule that refused, up to ten
for one check. While nobody can decide, for example during an outage of Dataverse, the page keeps its scope on hold. This
is recorded once a minute for a contact and site, and at most 100 times a minute, so do not count these entries.

A [custom rule](permissions.md) that runs out of time refuses nobody. It gives a running job back without counting a failure.
The job tries again until the rule answers or somebody cancels it. Look for **Given back** in its timeline and for the name of
the rule in the log.

### Follow a job

1. Select **Running jobs**, **Queued jobs** or **Awaiting input** on Overview. If you have an ID,
   enter it on Jobs. The reference can cover several jobs from the same call.
2. Select the job type to open its details. Check the current step, timing, worker and timeline. **Refresh** shows a new snapshot.
   Times use the browser's time zone. Point at a time for UTC.
3. Open **Job audit** to see who acted on this job across references. The timeline shows attempts, failures
   and saved steps. The job page shows the sizes of inputs and results without revealing their contents.

### Intervene in a job

- **Cancel job** ends queued and waiting jobs immediately. A running job gets a cancellation request and
  may still finish. Refresh to check the outcome. Cancellation cannot undo completed changes.
- **Retry failed job** queues a failed job with the same ID, original contact and input. It resets the failure
  count and skips saved steps. Check for changes made outside saved steps before retrying. An administrator
  can enable detailed logging for this job before the next attempt. Ask for a new upload if the job still
  had its temporary file. A visitor whose key expired must start a new job. Retry a scheduled job only when its
  schedule has no active run. A job whose data was [discarded](personal-data.md#data-of-jobs) cannot be retried or resubmitted.
- **Review this delivery** opens the failed webhook delivery. Check whether the receiver already processed
  the message before using **Send again** under **Webhooks**. A lost reply can look like a failed delivery.
- **Resubmit as new job** creates a new ID for the original contact and starts at the first step.
  Check for duplicate effects first. No saved steps, answers or results are transferred. This option
  requires an opted-in job such as the sample `case.checklist`, the current job version and an eligible
  successful or failed run. The service checks access again. A job can have only one direct resubmission.
  Follow **Original job** or **Resubmitted as** between the two pages. Both job audits show the single
  resubmission entry, which shows the administrator's Entra object ID and links to the new job. It uses the original
  reference. You can find it by either reference while both jobs are retained.

- **Release** lets one queued job run while the service is paused. Until then it reads **Held (paused)**, also after
  **Retry**, **Resubmit**, **Run now** or **Send again**.

Staff cannot answer a job that waits for input: the application decides who may answer. To release or discard groups of
jobs, use the [host commands](../contracts.md#commands-and-health). To pause the whole service, set `Paused` and restart.

On **Schedules**, **Run now** adds a run between scheduled times. Check the last job first. The
confirmation expires if the schedule changes, another run starts or someone retries the last job.
Even after the retry finishes, refresh the page and review the result before confirming a new run.

If another operator acted first, refresh and check the timeline before deciding what to do. Every administrative
action is audited. A confirmed change and its audit entry are stored together.

During an [upgrade](upgrade.md), route staff traffic to updated hosts before using these controls and refresh
open pages. Wait until all instances have been replaced before resubmitting jobs. After a rollback, check for
replacements and active runs before allowing retries on older staff pages.

## Switch an operation or job off

To run one build where a part of it must not be offered yet, or to stop a part that causes trouble, name it in the
settings and restart the instances:

```json
{
  "Portaqor": {
    "Disabled": ["order.export", "order.files"]
  }
}
```

- Use the names of operations, jobs and files registrations. `order.files` switches off all its actions, and
  `order.files.delete` only that one. A bare name switches off an operation and a job with the same name.
  To switch off just one of them, use its full label, such as `operation order.export` or `job order.export`.
  The label `files order.files` selects the files registration, and `operation order.files.delete` selects just its delete action.
- A name that is switched off answers like one that does not exist, so a page cannot tell the difference.
- A name that is not registered, a blank list entry or a nested object stops the start, so a mistake cannot leave something on.
- Schedules, and events with `Starts`, are off together with the job that they start. The sender of such an event gets
  the same refusal as for an unknown event.
- Settings of services stay valid. A service that is registered still needs its settings.
- The start does not look for the tables and columns in Dataverse. Everything that can be checked without Dataverse is still checked.
- A handler that starts such a job gets an `InvalidOperationException`. Switch off the operation as well.
- `check` and the log of the start list what is off.

Jobs that are stored already are not lost:

| Jobs of a type that is off | What happens |
| --- | --- |
| Queued | They wait and run when the type is on again. Pages cannot see or cancel them. The staff page can cancel them, and it reports that no worker supports them |
| Running | They end on instances that still offer the type. When such an instance stops, they wait |
| Waiting for input | Their deadline counts on, and nobody can answer |
| Ended | Their data goes at the usual time, also with `DiscardData`. `OnEnded` still runs, so what a job began is cleaned up |

Waiting jobs do not count for the limit of unfinished jobs of a contact or of the public. They keep their key of
`OneAtATime`, so no second job with that key can start before them when the type is on again. If the type
stays off for good, cancel them on the staff page. Until then they keep their input. Staff cannot
cancel a job that called [`DisallowCancelAsync`](../contracts.md#when-it-is-too-late-to-cancel): switch its type on again to let it end.

A lock of [`Exclusive`](../contracts.md#work-that-must-not-overlap) is shared with work that is still on, so a job of a type that is off gives it back
unless it runs right now. It takes the lock again before it goes on. Other work can have changed the record in between, also when the job
had begun. While a running instance still offers the type, the job keeps its lock.

During a rolling restart, instances with the old settings still offer what is off on the new ones.

## Metrics and alerts

Add an OpenTelemetry exporter for the source and meter `Portaqor`, as
[`Telemetry.cs`](../../samples/Sample.Host/Hosting/Telemetry.cs) does.

| Alert on | Meaning |
| --- | --- |
| `portaqor.jobs.oldest_ready` | Check for busy workers or slow Dataverse requests |
| `portaqor.jobs.lost_workers` | Workers stop renewing their leases |
| `portaqor.jobs.unknown` | No instance recognizes a queued job type or version |
| `portaqor.webhooks.paused` | Repeated failures have paused a webhook receiver |
| `portaqor.database.oldest_transaction` | A long transaction holds back events and clean-up |
| `portaqor.dataverse.request.duration` | Dataverse is slow |
| `portaqor.connections.refused` | An instance is full |

## Instances

Run at least two instances if the service must survive losing one. They share PostgreSQL and need no sticky
sessions. If another instance has a free worker, it can take over jobs within about 90 seconds.
Use [`Workers:Roles`](../contracts.md#workers-live-updates-and-files) to separate API and worker instances.
After changing settings or portal keys, restart one instance at a time.

For [SignalR](signalr.md), allow WebSocket upgrades on `/v1/signalr` and test reconnects through the
same proxy your users reach. With the Azure relay, budget one browser connection and one outbound
WebSocket per connected tab on the host. Include both in connection limits and capacity tests.

## Under load

Limit request rates and open connections at the proxy. Add instances before the CPU saturates.
Test peak traffic with one instance offline. The remaining instances need room for both calls and
reconnecting live streams. Dataverse throttling can also cause 503 responses. Check the
[Dataverse limits](../performance.md#size-your-deployment) before adding workers.

By default, Portaqor sets the Kestrel connection limit to one per 96 KiB available to the .NET runtime,
with a minimum of 1,024 connections. Half can serve requests. For example, if the runtime can use
768 MiB of a 1 GiB container, that gives 8,192 connections in total and 4,096 for requests.

Set `Portaqor:Live:StreamsPerInstance` to at most three quarters of the connections that serve requests.
In this example, set it to 3,072 or less to leave at least 1,024 for calls. The default of 5,000
triggers a startup warning here. Portaqor leaves the setting unchanged.

Watch `portaqor.connections.refused` and dropped connections at the proxy. When all 4,096 connections
for requests are in use, a new plain HTTP/1.x connection to Kestrel can receive 503 with `Retry-After`.
Portaqor closes new TLS and HTTP/2 connections without a response. Above the total limit, Kestrel drops
new connections. Respect `Retry-After` when retrying a call.
Allow 10 seconds for health checks and several consecutive failures before restarting an instance.

## When something is down

| Down | What happens |
| --- | --- |
| Dataverse | Calls that need it answer 503. Incoming events are stored, jobs wait. Administrators can still [stop things](#sessions-reasons-and-the-audit) |
| PostgreSQL | Signed-in reads without required audit work. Everything else answers 503 |
| An external service | Calls that need it answer 503, jobs wait |
| A webhook receiver | Retried for up to three days by default, then failed. A receiver that keeps failing is paused. See [settings per receiver](../contracts.md#webhook-endpoints) |
| One instance | Jobs continue on another, pages reconnect |

[Notifications for one active tab](live-updates.md#notify-one-active-tab) use the same PostgreSQL
database on every instance. A replacement instance can use the existing receipts. Until PostgreSQL
is reachable, pages cannot claim, renew or acknowledge. A lost acknowledgement or a failover that loses
recent commits can cause another delivery. An offline page can claim only while the notification is
still retained. Keep important deadlines and decisions in the application's records.

See [host commands and health responses](../contracts.md#commands-and-health) and [troubleshooting](troubleshooting.md).
