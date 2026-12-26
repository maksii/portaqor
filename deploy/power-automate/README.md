# Power Automate

Send events from cloud flows to your service. `portaqor.swagger.json` is a custom connector for its
[incoming calls](../../docs/contracts.md#incoming-calls).

Choose a registration before importing the connector.

| Backend | Caller | Event | Event data | Event ID |
| --- | --- | --- | --- | --- |
| [Order example](../../docs/guides/integrations.md#order-changes) from the connector definition | `flow` | `order.changed` | `{"number":"A-1","eventId":"flow-run-0001"}` | In the body |
| [Sample host](../../samples/Sample.Host/Integration/Flow.cs) | `flow` | `case.note` | `{"caseId":"<case GUID>","text":"Ready for collection"}` | In the `x-event-id` header |

For the sample, [prepare the comment key](#the-sample-comment-key) first. For either backend, set the key hash.

```
Portaqor__Callers__flow__KeyHashes__0 = sha256:<SHA-256 of a key of at least 32 characters>
```

## Custom connector with an API key

1. In Power Automate, create a custom connector with
   [Import an OpenAPI file](https://learn.microsoft.com/connectors/custom-connectors/define-openapi-definition).
2. Set the host to your service's address, without `https://`, and create a connection with the key.
3. Add **Send an event** to a flow. Set **Caller**, **Event** and **Event data** from the same row above.
   For `case.note`, set **Event ID** under advanced options and use an existing case ID.

Give each change its own event ID and keep it on retries. For a Dataverse row, check that both the ID and row
version have values before combining them. A missing version can cause later changes to count as duplicates.

```
@concat(triggerOutputs()?['body/smp_caseid'], '-', triggerOutputs()?['body/RowVersion'])
```

## HTTP action with an Entra ID token

Use the `flowapp` registration in the [order example](../../docs/guides/integrations.md#order-changes).
Send `POST https://<service>/v1/hooks/flowapp/order.changed` with the same order body, authentication
**Active Directory OAuth** and the caller's `Audience`.

```
Portaqor__Callers__flowapp__Issuer      = https://login.microsoftonline.com/<tenant>/v2.0
Portaqor__Callers__flowapp__Audience    = <application ID of the service's app registration>
Portaqor__Callers__flowapp__ClientIds__0 = <application ID of the flow's app registration>
```

With version 1 access tokens, the issuer is `https://sts.windows.net/<tenant>/`.

## Check a delivery

A `202` answer means stored. The action retries after 408, 429 and server errors.
Repeat the same ID to recover a lost answer. For 30 days by default, the response contains the original reference.
On the [staff page](../../docs/guides/operations.md#the-staff-page), find the reference in **Incoming events**.
Check the duplicate count and open the job. For `case.note`, verify that the case shows one new comment.
After a failed job, check for a saved comment before [retrying the job](../../docs/guides/operations.md#intervene-in-a-job).
Resending a duplicate event does not restart a failed job.

## The sample comment key

The [sample flow](../../samples/Sample.Host/Integration/Flow.cs) uses `UpsertAsync` to recover when the worker stops
after Dataverse writes a note and before PostgreSQL saves the step. The [simulator](../../samples/environment/mirage/model.mjs)
includes the key. For your own Dataverse environment, prepare the sample table before enabling the caller.

1. Add an optional single-line text column `smp_FlowKey` (64 characters) on `smp_comment`. Leave it null on ordinary
   comments. Keep it out of portal forms and the portal Web API field list.
2. Create the [alternate key](https://learn.microsoft.com/power-apps/maker/data-platform/define-alternate-keys-reference-records)
   `smp_CommentFlowKey` on `smp_flowkey` alone. Wait for **Active**. The jobs application user needs read, create
   and write access to comments and permission to link each comment to its case.
3. Send a new `x-event-id` per note and reuse it across retries. Use an opaque ID without personal data.
   The worker hashes the environment, caller, event name, case ID and event ID into a single key across the caller's
   sites. After the event ID expires in PostgreSQL, a replay still updates the same row in Dataverse.

Comments made before this column existed have no key. Reconcile any outstanding deliveries before replaying them.
