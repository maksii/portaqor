# Troubleshooting

Take the reference number of the error and search your logs or the [staff page](operations.md#the-staff-page) for it.

## The service does not start

The start lists every mistake at once. `check` tests settings and connections without serving.

| Symptom | Cause | What to do |
| --- | --- | --- |
| `Run the command: upgrade` | The database is older than the service | [Upgrade](upgrade.md) |
| `is too old` | The database or PostgreSQL does not fit the version | Run a newer version, or PostgreSQL 16 or later |
| System Administrator | An application user has too many rights | Give it only the [roles it needs](installation.md#4-dataverse) |
| `has a private key` | A key file holds the private key | Remove it and [replace the certificate](certificate-replacement.md#the-portals-signing-certificate) |
| `decides about access` | A written column also decides permissions | Name it in `ChangesAccess`, if intended |
| Not ready, or 503 after the start | PostgreSQL or Dataverse does not answer | Wait or fix the connection; it retries |

## A page gets sign_in

The log says `A call was refused before sign-in: Token <why>`. An ended portal session also gives `sign_in`.

| Why | Cause | What to do |
| --- | --- | --- |
| `Signature` | Another signing key | Compare `PublicKeys` with `/_services/auth/publickey` |
| `KeyEnded` | The pinned certificate ended | [Replace it](certificate-replacement.md) |
| `Issuer` | `Issuer` differs from the host name in the token | Name the custom or default domain that the token has |
| `Client` | The page's `clientId` differs | Use the `ClientId` of the site |
| `Expired`, `NotYetValid` | A wrong clock or an old token | Set the clock |
| `Subject` | The token is not for a contact | Sign in as a contact |

A warning that `/_services/auth/publickey` could not be read (status 302) is normal on a private site. Calls work, but you
get no notice of a new portal certificate. `configuration` in the browser means that the portal gives no token; its message
has Microsoft's error ID.

## A page gets network

| Cause | What to do |
| --- | --- |
| Wrong address | Check `url` in `createClient`. It must be HTTPS |
| Content security policy | Add the backend to `connect-src` |
| Wrong origin | Set `Origin` of the site to the portal's address |

## A call fails

| Symptom | Cause | What to do |
| --- | --- | --- |
| `denied` | A rule refused, or the row does not exist | See [why a call was denied](permissions.md#why-a-call-was-denied) |
| `invalid` | Bad input, or a plug-in refused | The answer names the field |
| `conflict` | The row changed since the page read it | Read again |
| `limited` | Too many calls | Wait for `Retry-After` |
| `failed` | An error in your handler | Read the exception in the log |
| `outcome_unknown` | The change may have happened | Read the state before trying again |
| `unavailable` | A dependency is away or the instance is full | See `/health/dependencies` |
| PostgreSQL unavailable, or writes fail | No free connection, full disk or no answer | Check the database server |
| `The host's code gave no token` | Your `DataverseToken` code or the token service | Fix the sign-in |

The [reference](../contracts.md#errors) has every code.

## Jobs do not run

[Find the job](operations.md#follow-a-job) by ID or reference. Compare its timing with the queue and worker
slots on Overview. A deferral delays the next attempt without consuming a failure.

| Symptom | Cause | What to do |
| --- | --- | --- |
| Future next attempt | A delay or retry is pending | Check the timeline and wait until the indicated time |
| Expired worker lease | The worker has not renewed it | Check Instances and refresh the job to see whether a worker took over |
| `waiting` | The job needs input | Check the input name and deadline. Send the answer from the application |
| Long `queued` | Workers busy, or a [limit](../contracts.md#workers-live-updates-and-files) reached | Add workers; check `Workers:Roles` |
| `queued` after a restore | The service is paused | [Release the work](backup-and-restore.md#after-a-restore) |
| Unknown job | No instance has this type or version | Deploy the version that does |
| `failed`, `time_limit` or `worker_lost` | The handler is too slow or the instance died | Read the job's timeline |

A failed job that used a temporary file needs a fresh upload. For a failed webhook, check the receiver
under Webhooks and use **Send again**. The message keeps its ID so the receiver can recognize it.

## No live updates

| Symptom | Cause | What to do |
| --- | --- | --- |
| Mode `polling` | A proxy buffers the stream | Turn buffering off |
| Updates arrive late | A connection pooler | Set `Database:DirectConnectionString` |
| Events stop, then `reset` | A long open database transaction | [Set the time limits](installation.md#5-postgresql) |
| Only one tab works | HTTP/1.1 | Serve over HTTP/2 |

## Incoming calls fail

| Answer | Cause | What to do |
| --- | --- | --- |
| 401 | Wrong credential, caller or event | Compare with the registration |
| 403 | A webhook of another Dataverse organization | Point it at the right site |
| 400 | Bad body, no event ID, or a query in the address | Dataverse: use **HttpHeader** |
| 503 | Busy or no database | Send again after `Retry-After` |
