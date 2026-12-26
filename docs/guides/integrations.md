# Integrations

Choose the entry point by the message the sender can deliver.

| Sender | Registration | Sample |
| --- | --- | --- |
| Dataverse row webhook | `DataverseTableEvent` | [Refresh an open case](../../samples/Sample.Host/Integration/Background.cs) |
| Unbound Dataverse custom API | `DataverseAction<T>` | [Queue an order review](#custom-apis-and-plug-ins) |
| Plug-in or HTTP client | `Event<T>` | [Send the same request directly](#custom-apis-and-plug-ins) |
| Power Automate | `Event<T>` | [Add a note](#power-automate) |
| Third-party service | `Event<T>` | [Record a signed shipment](../../samples/Sample.Host/Integration/Erp.cs) |

A caller can send any of its registered events. Give each system its own credential, sites and handlers.
Keep the job name, Dataverse action and destination in your code.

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

Put the SHA-256 of a random key of at least 32 characters in the [caller settings](../contracts.md#callers).
An HTTP client can then post the following request.

```http
POST /v1/hooks/erp/order.paid
Content-Type: application/json
x-api-key: <key>

{"orderId":"00000000-0000-4000-8000-000000000001","paymentId":"payment-42"}
```

A `202` response gives a reference. Staff can use it to follow the [job](jobs.md). On timeout or `503`, retry with
the same event ID and respect `Retry-After`. The same ID returns the original reference for 30 days by default.
A new payment needs a new ID. Workers can repeat interrupted steps, so make external changes idempotent.

## Dataverse webhooks

1. Register a caller with `CallerSignIn.ApiKey("x-api-key")`. Use `DataverseTableEvent("case-changed", "smp_case")` to
   refuse a webhook sent to the wrong table.
2. In the
   [Plug-in Registration Tool](https://learn.microsoft.com/power-apps/developer/data-platform/register-web-hook), register
   the webhook `https://<backend>/v1/hooks/<caller>/<event>` with the authentication type **HttpHeader**, your header name
   and the key. Dataverse calls port 443 only.
3. Register an asynchronous step for each of Create, Update and Delete. A synchronous step can roll back the user's change.
4. Do not register a step for `UpdateMultiple` beside `Update`, or a change can arrive twice.

The handler gets the row ID and the names of the changed columns: read the row again. Changes that your backend made itself
are ignored. On a site with `"ActAs": "PortalUser"` such a change can still arrive.

For row and action webhooks, a direct call by the pages or jobs application user at depth 1 gets `202`
with a fresh reference and no stored event or job. A downstream plug-in change at depth 2 still arrives.
If you set `ignoreOwnChanges: false` to include direct calls, make sure your handler cannot trigger itself.

Dataverse sends again only after 502, 503 or 504. Add a catch-up for changes that you must not miss.

## Custom APIs and plug-ins

The [review sample](../../samples/Sample.Host/Integration/OrderReview.cs) accepts one order ID and one request ID.
It starts the system job `order.review` in a saved step. The job checks the caller again and calls
`ExecuteAsync<None>("smp_ReviewOrder", ...)` as the jobs application user. Neither action ships with the sample
Dataverse solution. To use the example, define two [global actions](https://learn.microsoft.com/power-apps/developer/data-platform/custom-api)
with required `Guid` parameters `OrderId` and `RequestId`.

1. For `smp_RequestReview`, allow **Async Only** processing steps. Restrict who can execute the action and check
   access to the order in Dataverse. Portaqor sees the registered system as the originator.
2. Implement `smp_ReviewOrder` to perform the work and remember each `RequestId` with its result. A lost reply can
   lead to a second attempt. Grant the jobs user permission to execute this action.

Choose one delivery method per request. Registering both sends two independent events.

### Native webhook

Set `Portaqor__Callers__reviews__KeyHashes__0` to `sha256:<hex digest>`. Register an asynchronous post-operation
webhook on `smp_RequestReview`, with **HttpHeader** `x-portaqor-key`, at
`https://<backend>/v1/hooks/reviews/order.review`. Leave the primary table unset.

`DataverseAction<ReviewRequested>("order.review", "smp_RequestReview")` checks the organization and exact message.
Match JSON property names to the [input parameter keys](https://learn.microsoft.com/power-apps/developer/data-platform/use-webhooks).
Use `[property: JsonPropertyName("OrderId")]` on a record parameter to preserve capitalization. Portaqor discards
undeclared inputs and ignores output parameters, images and shared variables. Above 256 KB Dataverse may omit
the input parameters. The receiver then returns `400`. Keep requests small and check failed system jobs.

### Record-bound custom API

For a row notification from an API bound to a single case, register `DataverseTableEvent("cases", "smp_case")`.
In the handler, check `change.Message == "smp_ReviewCase"` before acting on `change.Row.Id`. Other messages
on the same table can reach this handler. The row notification carries no parameter values. Use a direct plug-in
when you need a typed payload. `DataverseAction<T>` accepts unbound messages only.

### Direct plug-in

Build [RequestReview.cs](../../samples/Sample.ServiceClient/RequestReview.cs) in your own
[plug-in project](https://learn.microsoft.com/power-apps/developer/data-platform/write-plug-in) with C# 10 or later.
Replace the example host with the [HTTPS DNS name](https://learn.microsoft.com/power-apps/developer/data-platform/access-web-services)
of your backend. Register an asynchronous post-operation step on `smp_RequestReview`. Set the organization ID in
unsecure configuration and the API key in secure configuration. Set `Portaqor__Callers__plugin__KeyHashes__0`
to `sha256:<hex digest>`.

The plug-in sends `OrderId` and `RequestId` as JSON to `/v1/hooks/plugin/order.review` with `x-api-key`. It asks
Dataverse to [retry transient errors](https://learn.microsoft.com/power-apps/developer/data-platform/handle-exceptions)
using the same request ID. The [local tests](../../tests/Portaqor.IntegrationTests/Rift/DataverseActionTests.cs)
exercise both HTTP formats, concurrent retries, the worker and a simulated action.

### Verify a review

Send a request with a new `RequestId`. In [Jobs](operations.md#follow-a-job), look for
`hook:reviews:order.review` or `hook:plugin:order.review`, then find `order.review` under the same reference.
The first job queues the second. Check that the second succeeded and that Dataverse recorded the requested
review once. If the reply was lost, check the action's record of `RequestId` before retrying. A new execution
of the native action has a new event ID even when you pass the same `RequestId`.

## Power Automate

Import the [custom connector](../../deploy/power-automate/README.md). For the [sample flow](../../samples/Sample.Host/Integration/Flow.cs),
[set up the comment key](../../deploy/power-automate/README.md#the-sample-comment-key) before configuring
`Portaqor__Callers__flow__KeyHashes__0`. Choose **Send an event**, caller `flow`, event `case.note`,
and set **Event ID** under advanced options. Send `{"caseId":"<case GUID>","text":"Ready for collection"}`.
The worker writes a comment and tells authorized pages to refresh.

### Order changes

To try the order example from the [connector definition](../../deploy/power-automate/portaqor.swagger.json)
in your own backend, register the scope and the caller you use. Choose `flow` for the API key or `flowapp`
for the HTTP action with an Entra ID token. [Configure that caller](../../deploy/power-automate/README.md).

```csharp
p.Scope("orders").WithoutRecord("Only the list needs refreshing.")
    .OnSites("customers").Allow(Rule.Roles("Order Manager"));

p.Caller("flow", CallerSignIn.ApiKey("x-api-key")).OnSites("customers")
    .Event<FlowOrder>("order.changed").EventId(input => input.EventId)
    .Handle((context, input, cancel) => context.Live.ChangedAsync("orders", "list", cancel));

p.Caller("flowapp", CallerSignIn.OAuth()).OnSites("customers")
    .Event<FlowOrder>("order.changed").EventId(input => input.EventId)
    .Handle((context, input, cancel) => context.Live.ChangedAsync("orders", "list", cancel));

public sealed record FlowOrder([StringLength(100)] string Number, [StringLength(200)] string EventId);
```

Send `{"number":"A-1","eventId":"flow-run-0001"}`. Here the ID comes from the body. A page following
scope `orders` and key `list` gets a change notice without the order number. It reads the list again
with the contact's permissions. Use a web role from your own site in place of `Order Manager`.

## Catch-up

A [catch-up](../contracts.md#catch-up) reads what changed in a table since its last run, deletions included. It needs
change tracking on the table. Change tracking cannot be switched off again.

## Calls going out

Register a [service](../contracts.md#outgoing-calls) and configure its [address and secrets](../contracts.md#services).
Call it from a job step, and send `step.IdempotencyKey` in the `Idempotency-Key` header with every change.
The [sample ERP](../../samples/Sample.Host/Integration/Erp.cs) accepts incoming `order.shipped` events with
`Callers:erp:Secrets`. Configure `Services:erp` independently to ask for prices.

## Outgoing webhooks

Register [message types](../contracts.md#outgoing-webhooks) and set the [receivers](../contracts.md#webhook-endpoints).
Messages are signed as [Standard Webhooks](https://github.com/standard-webhooks/standard-webhooks) and tried up to 10
times over about three days, with the same ID. A receiver that keeps failing is paused until staff resume it on the
[staff page](operations.md#the-staff-page).
