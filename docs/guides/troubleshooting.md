# Troubleshooting

If the error includes a reference, search for it on the [staff page](operations.md#the-staff-page) or in
the host logs. If a save timed out, **read the current state before sending a new request**. The first
request can finish after the browser disconnects.

- [Startup](#the-service-does-not-start) or [sign-in](#a-page-gets-sign_in)
- [Network errors](#a-page-gets-network) or [failed calls](#a-call-fails)
- [Jobs and schedules](#jobs-do-not-run), [live updates](#no-live-updates) or [incoming calls](#incoming-calls-fail)

## The service does not start

Run `<your host> check` to validate settings, registrations and connections without serving requests.
Fix the reported errors and run it again.

| Symptom | Cause | What to do |
| --- | --- | --- |
| `Run the command: upgrade` | The database is older than the service | [Upgrade](upgrade.md) |
| `is too old` | The database schema or PostgreSQL version is incompatible | Run a newer version, or PostgreSQL 16 or later |
| System Administrator | An application user has too many rights | Give it only the [roles it needs](installation.md#4-dataverse) |
| `has a private key` | A key file holds the private key | Remove it and [replace the certificate](certificate-replacement.md#the-portals-signing-certificate) |
| `decides about access` | A column you write also controls access | Name it in `ChangesAccess`, if intended |
| Not ready, or 503 after the start | PostgreSQL or Dataverse does not answer | Check the connection. The host retries automatically and logs `Startup checks are still open` with the reasons |
| Ready, but one site answers `unavailable` | The checks of its Dataverse environment are open | Look for `checks.<environment>` at `/health/dependencies` |

## A page gets sign_in

Check whether the portal session expired. If the user is still signed in, look for
`A call was refused before sign-in: Token <why>` in the host logs.

| Why | Cause | What to do |
| --- | --- | --- |
| `Signature` | The portal signed with a different key | Compare `PublicKeys` with `/_services/auth/publickey` |
| `KeyEnded` | The pinned certificate expired | [Replace it](certificate-replacement.md) |
| `Issuer` | `Issuer` differs from the host name in the token | Configure the custom or default domain in the token |
| `Client` | The page's `clientId` differs | Use the `ClientId` of the site |
| `Expired`, `NotYetValid` | A wrong clock or an old token | Check the server clock and request a fresh token |
| `Subject` | The token is not for a contact | Sign in as a contact |

A private site can redirect `/_services/auth/publickey` with status 302. Calls still work, but the backend
cannot warn you when the portal starts using a different certificate.

If the browser reports `configuration`, the portal did not issue a token. Check Microsoft's error ID in the
message and review the [portal settings](installation.md#2-the-portal).

### Check the settings of the portal

Some mistakes in the settings of a portal appear only in the browser, as `configuration`, `sign_in` or `network`. The service never sees
such a call, so its log says nothing. Give the command `check` the address that you use as `url` in `createClient`:

```bash
dotnet ServiceDesk.dll check --public-url https://api.example.com
```

The command reads up to four sites in parallel and lists the findings in site order. In both data models it marks these faults with `error:`

| Site setting | Fault |
| --- | --- |
| `Connector/ImplicitGrantFlowEnabled` | It is `False`, so the portal gives no token to a page |
| `ImplicitGrantFlow/RegisteredClientId` | The client ID of the service is missing, or written with other capital letters |
| `HTTP/Content-Security-Policy` | `connect-src`, or `default-src` without one, does not allow the address |

A setting that cannot be judged gets a `warning:` that it was not checked. This happens when it takes its value from an environment
variable, is inactive or exists several times, or when the [application user for pages](installation.md) may not read
site settings. For a policy with paths, the check uses the site's event stream address under the supplied URL.
An encoded slash (`%2F`) inside a path segment stays inside that segment. The command does not look at a policy that a proxy or a page adds, and does not call the address.

## A page gets network

| Cause | What to do |
| --- | --- |
| Wrong address | Check `url` in `createClient`. It must be HTTPS |
| Content security policy | Add the backend to `connect-src`. [`check --public-url`](#check-the-settings-of-the-portal) finds it |
| Wrong origin | Set `Origin` of the site to the portal's address |

## A call fails

| Symptom | Cause | What to do |
| --- | --- | --- |
| `denied` | A rule refused, or the row does not exist | See [why a call was denied](permissions.md#why-a-call-was-denied) |
| `invalid` | Invalid input or a plug-in refusal | Check `errors` for field messages. For a plug-in refusal, use [detailed logging](operations.md#logs-and-the-reference-number) |
| `conflict` | The row changed since the page read it | Read again |
| `limited` | Too many calls | Wait for `Retry-After` |
| `failed` | An error in your handler | Read the exception in the log |
| `in_progress` | The first request is still running | Wait, then retry with the same [idempotency key](../contracts.md#repeated-requests) and content |
| `already_done` | The change succeeded but its result is not kept, for example because of [`DiscardResult`](personal-data.md#results-of-operations) | Refresh the record. Do not repeat the change |
| `outcome_unknown` | The change may have happened | Check the current state and the original reference before deciding whether a new request is safe |
| `key_reused` | Different content used the same key | Use a fresh key for each distinct change |
| `unavailable` | A dependency is unavailable or the instance is full | See `/health/dependencies` |
| PostgreSQL unavailable, or writes fail | No free connection, full disk or no answer | Check the database server |
| `The host's code gave no token` | Your `DataverseToken` code or the token service | Fix the sign-in |

See [HTTP errors](../contracts.md#errors) for status codes and the response format.

## Jobs do not run

[Find the job](operations.md#follow-a-job) by ID or reference. Compare its timing with the queue and worker
slots on Overview. A deferral delays the next attempt without consuming a failure.

| Symptom | Cause | What to do |
| --- | --- | --- |
| Future next attempt | A `DelayAsync` or retry is pending | Check the timeline and wait until the indicated time |
| Expired worker lease | The worker has not renewed it | Check Instances and refresh the job to see whether a worker took over |
| `waiting` | The job needs input | Check the input name and deadline. Send the answer from the application |
| Long `queued` | Workers are busy or a [limit](../contracts.md#workers-live-updates-and-files) was reached | Check `Workers:Roles` and worker capacity |
| `queued` after a restore | The service is paused | [Release the work](backup-and-restore.md#after-a-restore) |
| Unknown job | No instance has this type or version | Deploy the version that does |
| `failed`, `time_limit` or `worker_lost` | The handler is too slow or the instance died | Read the job's timeline |

If a [scheduled job](jobs.md#schedule-a-job) never appeared, check **Schedules** for its owner site, time
zone and last job. Look in the host logs for `missed` (outside the allowed window) or `overlap` (the
previous job was still active). Check whether the service is paused after a restore.

A failed job that still had its temporary file needs a fresh upload. Before using **Send again** under **Webhooks**,
check whether the receiver processed the original message. The message keeps its ID so the receiver can
recognize a duplicate.

## No live updates

| Symptom | Cause | What to do |
| --- | --- | --- |
| Mode `connecting` | The service cannot be reached, or answers with an error | Read the second argument of [`onMode`](../../src/client/README.md#live-updates). The client keeps trying |
| Mode `polling` | A proxy may buffer the stream | Turn buffering off |
| Updates arrive late | A connection pooler | Set `Database:DirectConnectionString` |
| Repeated `reset` with `delayed` | A long database transaction can hold up events | Check `portaqor.database.oldest_transaction` and [set time limits](installation.md#5-postgresql) |
| `reset` with `position` | The position is no longer available | Reread the current state and continue from the new [stream position](../contracts.md#live-stream) |
| Ordinary streams stall when you open several tabs | HTTP/1.1 connection limit | Serve over HTTP/2 |
| A reminder appears in only one tab | `OneActiveTab` shares a claim across devices on the site | Use `AllTabs` if every view should update |
| A `notice` arrives without a message | The hint only prompts a check | Check [notification subscriptions](live-updates.md#notify-one-active-tab), focus, current permissions and expiry. Another tab may already have claimed it |
| A reminder appears twice | A handler rejected the message or the lease expired before acknowledgement | Compare `deliveryId`. Make the handler safe to repeat and wait for its work before returning |

## Incoming calls fail

| Answer | Cause | What to do |
| --- | --- | --- |
| 401 | Wrong credential, caller or event | Compare with the registration |
| 403 | A webhook of another Dataverse organization | Point it at the right site |
| 400 | Bad body, no event ID, or a query in the address | Dataverse: use **HttpHeader** |
| 413, 415 | Oversized body or unsupported encoding | Check [caller limits](../contracts.md#callers) and omit `Content-Encoding` |
| 503 | Busy or no database | Send again after `Retry-After` with the same event ID |

A `202` confirms receipt only. Look up the reference under **Incoming events** and **Jobs**. A duplicate
returns the original reference. A [direct Dataverse change](integrations.md#dataverse-webhooks) by an
application user can return a fresh reference with no stored job.
