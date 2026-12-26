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

It logs the input fields that a registration names with `Logs`, and Dataverse error texts. Use it to see what a plug-in
said when a call answers `invalid`.

## The staff page

[Add it to your host](installation.md#12-the-staff-page), then open `/admin` and sign in with Entra ID.

| Page | What it shows and does |
| --- | --- |
| Overview | Warnings, queue, connections, instances, refused calls |
| Jobs | State, steps, errors and log. An Admin can cancel or retry |
| Schedules | Next and last runs. An Admin can run one now |
| Problems, Reference | Denied and failed calls, and everything with one reference |
| Audit | Who did what |
| Incoming events, Webhooks | What arrived and was sent. An Admin can resume a receiver or send again |
| Temporary data | Temporary files and events for pages |
| Detailed logging | Switch it on and off |

`Portaqor Viewer` changes nothing. Read the warnings on Overview after every start.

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
