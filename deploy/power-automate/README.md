# Power Automate

Send events from cloud flows to your service. `portaqor.swagger.json` is a custom connector for its
[incoming calls](../../docs/contracts.md#incoming-calls).

Register the flow:

```csharp
var flow = p.Caller("flow", CallerSignIn.ApiKey("x-api-key")).OnSites("portal");
flow.Event<OrderPaid>("order.paid").EventId(input => input.PaymentId).Handle(...);
```

```
Portaqor__Callers__flow__KeyHashes__0 = sha256:<SHA-256 of a key of at least 32 characters>
```

The sample host has this caller with the event `case.note` and the data `{ "caseId": "...", "text": "..." }`; its ID is the
header `x-event-id`.

## Custom connector with an API key

1. In Power Automate, create a custom connector with
   [Import an OpenAPI file](https://learn.microsoft.com/connectors/custom-connectors/define-openapi-definition).
2. Set the host to your service's address, without `https://`, and create a connection with the key.
3. Add the action **Send an event** to a flow.

Give each change its own event ID, and the same one when the flow sends it again. For a Dataverse row, use its ID and row
version:

```
@concat(triggerOutputs()?['body/smp_caseid'], '-', triggerOutputs()?['body/RowVersion'])
```

## HTTP action with an Entra ID token

Send `POST https://<service>/v1/hooks/flow/order.paid` with a JSON body, authentication **Active Directory OAuth**, and the
`Audience` of the caller.

```csharp
var flow = p.Caller("flow", CallerSignIn.OAuth()).OnSites("portal");
```

```
Portaqor__Callers__flow__Issuer      = https://login.microsoftonline.com/<tenant>/v2.0
Portaqor__Callers__flow__Audience    = <application ID of the service's app registration>
Portaqor__Callers__flow__ClientIds__0 = <application ID of the flow's app registration>
```

With version 1 access tokens, the issuer is `https://sts.windows.net/<tenant>/`.

A `202` answer means stored. The action retries after 408, 429 and server errors.
Repeat the same ID to recover a lost answer. For 30 days by default, the response contains the original reference.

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
