# Integrations

Other systems call your backend, and your backend calls them. You register each of them.

## Incoming calls

Register a [caller and its events](../contracts.md#incoming-calls), with an API key, an Entra ID token, Standard Webhooks
or an HMAC signature:

```csharp
var erp = p.Caller("erp", CallerSignIn.ApiKey("x-api-key")).OnSites("customers");
erp.Event<OrderPaid>("order.paid")
    .EventId(input => input.PaymentId)
    .Handle((context, input, cancel) => context.Live.ChangedAsync("order", input.OrderId, cancel));

p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());

public sealed record OrderPaid(Guid OrderId, [StringLength(200)] string PaymentId);
```

The call is stored, answered with `202` and then run like a [job](jobs.md). A repeated event ID is ignored for 30 days.
Put the SHA-256 of the key into the [settings](../contracts.md#callers).

## Dataverse webhooks

1. Register a caller with `DataverseEvent` and `CallerSignIn.ApiKey("x-api-key")`.
2. In the
   [Plug-in Registration Tool](https://learn.microsoft.com/power-apps/developer/data-platform/register-web-hook), register
   the webhook `https://<backend>/v1/hooks/<caller>/<event>` with the authentication type **HttpHeader**, your header name
   and the key. Dataverse calls port 443 only.
3. Register an asynchronous step for each of Create, Update and Delete. A synchronous step can roll back the user's change.
4. Do not register a step for `UpdateMultiple` beside `Update`, or a change can arrive twice.

The handler gets the row ID and the names of the changed columns: read the row again. Changes that your backend made itself
are ignored. On a site with `"ActAs": "PortalUser"` such a change can still arrive.

Dataverse sends again only after 502, 503 or 504. Add a catch-up for changes that you must not miss.

## Power Automate

Import the [custom connector](../../deploy/power-automate/README.md).

## Catch-up

A [catch-up](../contracts.md#catch-up) reads what changed in a table since its last run, deletions included. It needs
change tracking on the table. Change tracking cannot be switched off again.

## Calls going out

Register a [service](../contracts.md#outgoing-calls); its address and secrets are [settings](../contracts.md#services).
Call it from a job step, and send an `Idempotency-Key` header with every change.

## Outgoing webhooks

Register [message types](../contracts.md#outgoing-webhooks) and set the [receivers](../contracts.md#webhook-endpoints).
Messages are signed as [Standard Webhooks](https://github.com/standard-webhooks/standard-webhooks) and tried up to 10
times over about three days, with the same ID. A receiver that keeps failing is paused until staff resume it on the
[staff page](operations.md#the-staff-page).
