# Operations

Watch the service, find a failed call and decide how many instances to run.

## Health

| Address | Use it for |
| --- | --- |
| `/health/live` | Restarting a stuck process |
| `/health/ready` | Sending traffic. 200 after the startup checks, or 90 seconds after the start when a Dataverse does not answer |
| `/health/dependencies` | Monitoring Dataverse, PostgreSQL and the staff sign-in certificate. Do not restart on it |

A full database disk does not show here, so watch its free space.

## Logs and the reference number

Every error that a page shows has a reference, such as `7KQ2-M4XD`. The same reference is in the log, the job, the audit
and the staff page.

The reference, environment and site are in the log scope. Switch scopes on for each logger: `IncludeScopes` for
OpenTelemetry, and for the console:

```json
{ "Logging": { "Console": { "FormatterName": "simple", "FormatterOptions": { "IncludeScopes": true } } } }
```

For more detail about one contact, operation or job, switch on detailed logging, here or on the staff page:

```bash
<your host> log detail contact <contact id> --hours 2
<your host> log detail end <id>
```

Detailed logging includes the input fields a registration names with `Logs`. To see what a plug-in said when a call
answers `invalid`, look up the reference in the host logs. Even after secret redaction, Dataverse error messages
can contain personal data. Portaqor keeps them out of the staff journal. Restrict access to the host logs.

## The staff page

[Add it to your host](installation.md#12-the-staff-page), then open `/admin` and sign in with Entra ID.

| Page | What it shows and does |
| --- | --- |
| Overview | Warnings, queue, connections, instances, refused calls |
| Jobs | Filter by job ID, state, type, contact or reference. Open a job for its worker, progress, steps, log and audit |
| Schedules | Next and last runs. An Admin can run one now |
| Problems, Reference | Denied and failed calls, and everything with one reference |
| Audit | Who did what |
| Incoming events, Webhooks | What arrived and was sent. An Admin can resume a receiver or send again |
| Temporary data | Temporary files and events for pages |
| Detailed logging | Switch it on and off |

Both roles can inspect jobs. Only a confirmed `Portaqor Admin` can make changes.
Read the warnings on Overview after every start.

### Follow a job

1. Select **Running jobs**, **Queued jobs** or **Jobs waiting for input** on Overview. If you have an ID,
   enter it on Jobs. The reference can cover several jobs from the same call.
2. Open the job type. Check the current step, timing, worker and timeline. **Refresh** shows a new snapshot.
   Times use the browser's time zone. Point at a time for UTC.
3. Open **Job audit** to see who acted on this job across references. The timeline shows attempts, failures
   and saved steps. The job page shows the sizes of inputs and results without revealing their contents.

### Intervene in a job

- **Cancel job** ends queued and waiting jobs immediately. A running job gets a cancellation request and
  may still finish. Refresh to check the outcome. Cancellation cannot undo completed changes.
- **Retry failed job** queues a failed job with the same ID, original contact and input. It resets the failure
  count and skips saved steps. Check for changes made outside saved steps before retrying. An administrator
  can enable detailed logging for this job before the next attempt. Ask for a new upload if the job used
  a temporary file. For a webhook, use **Send again** under **Webhooks**. A visitor whose key expired
  must start a new job. A scheduled job can be retried only when its schedule has no active run.
- **Resubmit as new job** creates a new ID for the original contact and starts at the first step.
  Check for duplicate effects first. No saved steps, answers or results are transferred. This option
  requires an opted-in job such as the sample `case.checklist`, the current job version and an eligible
  successful or failed run. The service checks access again. A job can have only one direct resubmission.
  Follow **Original job** or **Resubmitted as** between the two pages. Both job audits show the single
  resubmission entry, which names the administrator and links to the new job. It uses the original
  reference. You can find it by either reference while both jobs are retained.

On **Schedules**, **Run now** adds a run between scheduled times. Check the last job first. The
confirmation expires if another run starts or the registered schedule changes.

If another operator acted first, refresh and check the timeline before deciding what to do. Every administrative
action is audited. A confirmed change and its audit entry are stored together.

During an [upgrade](upgrade.md), route staff traffic to updated hosts before using these controls and refresh
open pages. Wait until all instances have been replaced before resubmitting jobs. After a rollback, check for
replacements and active runs before allowing retries on older staff pages.

## Metrics and alerts

Add an OpenTelemetry exporter for the source and meter `Portaqor`, as
[`Telemetry.cs`](../../samples/Sample.Host/Hosting/Telemetry.cs) does.

| Alert on | Meaning |
| --- | --- |
| `portaqor.jobs.oldest_ready` | Jobs wait: too few workers, or Dataverse is slow |
| `portaqor.jobs.lost_workers` | Instances die or freeze |
| `portaqor.jobs.unknown` | No instance can run a job |
| `portaqor.webhooks.paused` | A receiver fails |
| `portaqor.database.oldest_transaction` | A long transaction holds back events and clean-up |
| `portaqor.dataverse.request.duration` | Dataverse is slow |
| `portaqor.connections.refused` | An instance is full |

## Instances

Run at least two when an outage matters. They share PostgreSQL and need no sticky sessions. The jobs of a lost instance
continue on another within about 90 seconds, if it has a free worker. `Workers:Roles` splits page instances from job
instances. Restart instances one after another after a change of settings or portal keys.

## Under load

An instance that Dataverse cannot keep up with answers 503 with `Retry-After`. Run more instances before the processor is
full.

An instance holds one connection for each 96 KB of its memory and serves half of them, live streams included: 4,096 at
1 GB. Set `Portaqor:Live:StreamsPerInstance` (default 5,000) below that, with room for calls. Give health checks 10 seconds
and several failures before a restart.

## When something is down

| Down | What happens |
| --- | --- |
| Dataverse | Calls that need it answer 503. Incoming events are stored, jobs wait |
| PostgreSQL | Signed-in reads without required audit work. Everything else answers 503 |
| A system that you call | Calls that need it answer 503, jobs wait |
| A webhook receiver | Retried for three days, then failed. A receiver that keeps failing is paused |
| One instance | Jobs continue on another, pages reconnect |

The [commands](../contracts.md#commands-and-health) of your host are listed in the reference.
