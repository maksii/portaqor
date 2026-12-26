# How it works

A portal page calls your .NET backend, which checks the contact's rights, works in Dataverse with application users and
keeps its state in PostgreSQL.

![The page gets a token from the portal and calls the backend. The backend checks the call, runs your handler, which
reads and writes Dataverse, stores the result in PostgreSQL and answers the page.](images/request-pipeline.svg)

## The way of a call

1. The page gets a token from its portal and sends it in the `Authorization` header.
2. Portaqor checks the origin, the client version and the token, with the public keys of that site only. A copied token
   works until it expires, 15 minutes by default.
3. It checks the call limit and the body, then decides whether the call is [allowed](#authorization).
4. A call that changes something carries an idempotency key. A repeated key returns the stored result.
5. Your handler runs. It reaches only the rows that passed the rule and the columns that you declared.
6. Result, audit entry, live updates, new jobs and outgoing webhooks are stored in one PostgreSQL transaction.
7. The page gets the result, or an error code with a reference number that staff can search for.

Dataverse is not part of that transaction. If a handler has changed Dataverse and then fails, the page gets
`outcome_unknown` and nothing is repeated.

Each environment has a budget of parallel Dataverse requests, shared fairly between portals. Outside
`Development` the service does not start when an application user is a System Administrator.

## Authorization

Each operation, job, file action and live scope has a [rule](contracts.md#rules):

| Rule | Decides by |
| --- | --- |
| Baseline | The web roles and table permissions of the portal |
| Access path | Joins from the contact to the row, from your [configuration](contracts.md#access-paths) |
| Custom | Your .NET code |

You can combine rules. With `Rule.All`, every rule must allow the row. With `Rule.Advised`, your code sees the result
of a permission, role or access path check. It can keep the rule's row filters, deny access or make its own decision.
An unsupported check denies access before your code runs.

In your own route, inject `IPortalIdentityVerifier` to verify the portal token. This checks identity only.
Your route decides who may proceed. It must check the contact's status itself if the decision requires it.

The configuration names the permission model of each portal, `Standard` or `Enhanced`. If the site record in Dataverse
says otherwise, baseline operations of that portal are refused.

Roles and permissions are cached for 60 seconds by default. The portal can take up to 15 minutes to apply a change.
Anything that cannot be checked is denied. Column permissions of the portal are not applied: each operation lists its
columns.

On a site with enhanced authorization a row must also pass the record filters of Power Pages.
[Permissions](guides/permissions.md#the-permission-model) says who applies them.

## Jobs

A job is a row in PostgreSQL, created in the same transaction as the call that started it. If the worker is lost, another one
takes its job over after about a minute. A job runs at least once: your handler saves named steps, and a new attempt skips
the finished ones. Access is checked before every attempt and every 30 seconds.

Workers use PostgreSQL to queue a [scheduled job](contracts.md#schedules) at most once per due time.
The job can tell when it was due, how many runs were skipped and whether staff started it manually.

[Incoming events](guides/integrations.md) use the same workers. A plug-in, Power Automate or another service calls a
registered endpoint. Dataverse can also send a webhook for a row change or an unbound Custom API. A `202` response
acknowledges receipt.

Staff can find a job and its audit by job ID. Retrying a failed job keeps its finished steps. If you allow
resubmission, Portaqor checks the original contact's access again and creates a linked job with a new ID.
It runs from the beginning, so every change can happen again.

## Live updates

Each browser tab holds one streaming response open. When a row changes, the page reads it again with its own rights.
A page can also tell other contacts following the same scope that someone opened it. This skips every tab of the sender.

A maintenance notice goes to every authorized stream on the selected sites, including visitors following a job.
Use only public information in these messages.

Every event has a position, so a page that reconnects gets what it missed, or `reset`. Access is checked again about
every 30 seconds. Production needs HTTP/2.

## Files

Portaqor passes files between the page and Dataverse notes and keeps no lasting copy. Access to a row is not access to
all its notes: only notes that start with the portal's marker, `*WEB*` by default, are files. A note marked `*PRIVATE*`
is visible only to its creator, and only the creator replaces or deletes a note.

Files of jobs wait in PostgreSQL in unlogged tables, at most 24 hours. A database crash or failover loses them, and their
jobs fail. Leave them out of dumps with `--no-unlogged-table-data`. If your code unpacks a ZIP or Office file, limit the
unpacked size.

## What is stored where

| Where | What |
| --- | --- |
| Dataverse | Your business data, contacts, roles, permissions and notes |
| PostgreSQL, schema `portaqor` | Jobs, events, idempotency keys, audit, denied and failed calls, temporary files and Data Protection keys |
| Memory of an instance | Cached roles and permissions |

[Retention](contracts.md#database-limits-and-retention) is configurable. The audit holds contact IDs, not names.

## Several instances

Run several instances on one PostgreSQL 16 or later, without sticky sessions, Redis or a message broker. Call limits
for signed-in contacts count on each instance, limits for visitors over all of them. When PostgreSQL is down, signed-in read-only operations without required audit still work and everything else
answers 503.
