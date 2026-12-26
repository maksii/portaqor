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
