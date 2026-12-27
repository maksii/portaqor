# Power Automate

Use the [custom connector definition](portaqor.swagger.json) to send [incoming calls](../../docs/contracts.md#incoming-calls)
to your service. Create the cloud flow in Power Automate.

Choose a registration before importing the connector. The order alert routes require the
[1.1.0 sample host](../../docs/guides/integrations.md#choose-an-incoming-event) or later. In the 1.0.0 and
1.1.0-rc.2 sample hosts, the `flow` caller accepts only `case.note`. Their connector's `order.changed`
example requires a separate registration in your own backend.

| Backend | Caller | Event | Event data | Event ID |
| --- | --- | --- | --- | --- |
| [Order alerts](../../samples/Sample.Host/Integration/OrderAlerts.cs) | `orderflow` | `order.changed` | `{"number":"A-1","eventId":"flow-run-0001"}` | In the body |
| [Sample host](../../samples/Sample.Host/Integration/Flow.cs) | `flow` | `case.note` | `{"caseId":"<case GUID>","text":"Ready for collection"}` | In the `x-event-id` header |

The sample host registers these callers only when configured. The default Docker sample leaves both disabled.
For `case.note`, [prepare the comment key](#the-sample-comment-key) first. Set the key hash for each caller
you need and restart the host. Generate a separate random key for each.

```
Portaqor__Callers__orderflow__KeyHashes__0 = sha256:<SHA-256 of a key of at least 32 characters>
Portaqor__Callers__flow__KeyHashes__0 = sha256:<SHA-256 of a key of at least 32 characters>
```

## Custom connector with an API key

1. In Power Automate, create a custom connector with
   [Import an OpenAPI file](https://learn.microsoft.com/connectors/custom-connectors/define-openapi-definition).
2. Replace `portaqor.contoso.example` with the host name of your HTTPS service, without `https://`.
   The cloud flow must be able to reach it. Create a connection with the original key.
3. Add **Send an event** to a flow. Set **Caller**, **Event** and **Event data** from the same row above.
   For `case.note`, set **Event ID** under advanced options and use an existing case ID.

Give each change its own opaque event ID and reuse it on retries. If the flow sends one event per run, use
[`workflow().run.name`](https://learn.microsoft.com/azure/logic-apps/expression-functions-reference#workflow)
in the expression editor. A new run has a new name. To retry the same change across runs, save and reuse its
original event ID.

## HTTP action with an Entra ID token

Use the `flowapp` registration in the [order example](../../samples/Sample.Host/Integration/OrderAlerts.cs).
Register the service API and calling application separately in Entra ID. Use
[client credentials](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-client-creds-grant-flow)
for the caller and store its credential in the calling system. If the API requires application
assignment, grant the calling application access there too. Portaqor checks the issuer, audience,
tenant and allowed client IDs. An application role alone cannot authorize an unlisted client.

Send `POST https://<service>/v1/hooks/flowapp/order.changed` with the same order body, authentication
**Active Directory OAuth** and the service as the audience. Use the flow application's credentials.
Portaqor rejects delegated Entra tokens. For version 2 access tokens, use the tenant GUID in the issuer.

```
Portaqor__Callers__flowapp__Issuer      = https://login.microsoftonline.com/<tenant>/v2.0
Portaqor__Callers__flowapp__Audience    = <application ID of the service's app registration>
Portaqor__Callers__flowapp__ClientIds__0 = <application ID of the flow's app registration>
```

With version 1 access tokens, the issuer is `https://sts.windows.net/<tenant>/`. Match the backend's
[`Audience` to the token's `aud` claim](https://learn.microsoft.com/entra/identity-platform/claims-validation#validate-the-audience)
exactly, including any trailing slash. Version 1 can use the service's application ID URI.

## Check a delivery

A `202` answer confirms receipt. Check the action's retry policy for 408, 429 and server errors.
Repeat the same ID to recover a lost answer. For 30 days by default, the response contains the original reference.
On the [staff page](../../docs/guides/operations.md#the-staff-page), open **Incoming events**. Filter by
**From** and **Event**, then match the reference. Check the duplicate count and open the job to confirm success.
For `case.note`, verify that the case shows one new comment.
For `order.changed`, check the [`orders.notify` job and Order Desk notice](../../docs/guides/integrations.md#order-changes).
After a failed note delivery, check for a saved comment before [retrying the job](../../docs/guides/operations.md#intervene-in-a-job).
Resending a duplicate event does not restart a failed job.

## The sample comment key

The 1.0.0 sample creates comments without an alternate key. [Drain its deliveries](../../docs/guides/upgrade.md#upgrade-in-stages)
before switching workers. From 1.1.0-rc.2, the [sample handler](../../samples/Sample.Host/Integration/Flow.cs)
uses `UpsertAsync` to recover when the worker stops
after Dataverse writes a note and before PostgreSQL saves the step. The [simulator](../../samples/environment/mirage/model.mjs)
includes the key. In your own Dataverse environment, supply the sample case and comment tables before enabling
the caller. The [Dataverse solution](../dataverse-solution/README.md) provides security roles only.

1. Add an optional single-line text column `smp_FlowKey` (64 characters) on `smp_comment`. Leave it null on ordinary
   comments. Keep it out of portal forms and the portal Web API field list.
2. Create the [alternate key](https://learn.microsoft.com/power-apps/maker/data-platform/define-alternate-keys-reference-records)
   `smp_CommentFlowKey` on `smp_flowkey` alone. Wait for **Active**. The jobs application user needs read, create
   and write access to comments and permission to link each comment to its case.
3. Send a new `x-event-id` per note and reuse it across retries. Use an opaque ID without personal data.
   The worker hashes the environment, caller, event name, case ID and event ID into a single key across the caller's
   sites. After the event ID expires in PostgreSQL, a replay still updates the same row in Dataverse.

Comments made before this column existed have no key. Reconcile any outstanding deliveries before replaying them.
