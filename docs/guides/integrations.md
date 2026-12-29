# Integrations

Your .NET backend can call an external API for a signed-in Power Pages user. For example, a customer
can see an order price while the ERP key stays on the server. You decide who can run the operation
and which fields the page receives.

- [Call an API from a page](#call-an-external-api-from-power-pages) for a result the user needs now.
- [Receive an event](#incoming-calls) from another system and process it in a worker.
- [Request a review from Power Apps](power-platform.md) or [notify a web role](#order-changes) from a flow or external API.
- [Call a service from a job](#calls-going-out) or [send a webhook](#outgoing-webhooks) in the background.

## Call an external API from Power Pages

The browser calls a named operation on your backend. It authenticates with a
[Power Pages ID token](implicit-grant.md). The backend checks the operation's rule and signs in to the
external service separately. The page supplies the operation's typed input. Keep the destination URL,
HTTP method, service credential and any privileged headers on the server.

For a service that only needs the signed-in contact, see [the C# example without a business record](implicit-grant.md#call-an-external-service).
For a decision that also depends on a Dataverse row, try the order price example below.

### Read an order price

1. [Start the local sample](try.md#start) and sign in as `ada` at `http://127.0.0.1:8101/orders`.
2. Open the browser console on that page. Use the [sample's existing client](../../samples/environment/pages/sample.js)
   to request the price of SO-1001.

   ```js
   const { portaqor } = await import('/sample.js');
   await portaqor.run('order.price', {
     orderId: '04de4000-0000-4000-8000-000000000001'
   });
   ```

3. Expect `{ amount: 501 }` from the simulated ERP. In the browser's Network panel, find
   `POST /v1/customers/operations/order.price`. The browser talks to your backend. The ERP key stays
   on the server. Keep the browser's bearer token private.
4. Repeat just the `portaqor.run` call with the ID ending in `0003` for SO-1003. That order belongs
   to another account. The call rejects with `denied` and HTTP 403.

### Find the denied request

1. In the Network panel, open the 403 response for `order.price`. If it contains a `reference`,
   copy just that value. The browser client exposes it as `error.reference`.
2. Open the [sample staff page](try.md#look-around) at `http://127.0.0.1:8100/admin` as **Viktor Viewer**.
3. Under [**Find a reference**](operations.md#logs-and-the-reference-number), enter the number and choose **Find**.
   Look for `order.price` under **Requests**. If the entry hasn't appeared yet, refresh after a few seconds.

### How the backend authorizes the price

The [sample host](../../samples/Sample.Host/Program.cs) registers
[`order.price`](../../samples/Sample.Host/Integration/Erp.cs) when `Portaqor:Services:erp` is configured.
The operation combines two rules with `Rule.All`.

1. `Rule.Baseline()` requires permission to read the requested order.
2. `Rule.Custom<ErpReleasesPrices>()` looks up the order's account in Dataverse and asks the ERP
   whether it releases prices for that account. The page cannot choose the account.
3. Only after both checks pass does the handler read the order number, request the price through
   `context.Service("erp")` and return a typed `Price` containing only `Amount`.

The [integration test](../../tests/Portaqor.IntegrationTests/SampleConsumer/SampleSystemTests.cs)
also covers a contact who can read the order but whose account cannot see prices.

### Connect your own service

Register a [named service](../contracts.md#outgoing-calls) in your .NET host. For an API key, the sample
uses `p.Service("erp", ServiceSignIn.ApiKey("x-api-key"))`. Set `Portaqor__Services__erp__Url` to your
HTTPS base URL and supply `Portaqor__Services__erp__Key` from a server-side secret source. For OAuth
client credentials, managed identity or a custom .NET handler, choose the matching
[authentication settings](../contracts.md#services).

In the operation, choose a fixed relative path or build one from validated values. Never forward an
arbitrary browser URL, headers or Dataverse query. Map the service response to a result type you own.
Use `ReadOnly()` for reads. If the service takes its question by POST, [mark that path](../contracts.md#questions-by-post).
If an old service starts work on GET, [mark that too](../contracts.md#changes-by-get), or a retry starts it again.
For a change, plan for [retries](../contracts.md#repeated-requests)
and make sure the receiving system recognizes duplicate writes.

## Choose an incoming event

Use the sample host from the same checkout as the library. The [default Compose stack](../../deploy/compose.yml)
configures `dataverse`, `dataverse-second` and `erp`. The [sample registrations](../../samples/Sample.Host/Integration/Background.cs)
enable the other callers only when you configure them, on the primary environment's sites. Configure every
host that accepts or processes these events.

Upgrading from 1.0.0? [Drain pending Dataverse events](upgrade.md#incoming-events) with the original
workers. Also drain any registration you plan to change from `Handle` to `Starts`.

| Sender | Registration | Sample |
| --- | --- | --- |
| Dataverse row webhook | `DataverseTableEvent` | [Refresh an open case](../../samples/Sample.Host/Integration/Background.cs) |
| Unbound Dataverse custom API | `DataverseAction<T>` | [Queue an order review](#custom-apis-and-plug-ins) |
| Dataverse plug-in with an initiating user | `DataversePlugin<T>` | [Check the order owner and notify the Order Desk](power-platform.md) |
| Plug-in or HTTP client acting as a system | `Event<T>` | [Request the review directly](#direct-plug-in) |
| Power Pages Server Logic | `Event<T>` | [Ask the Order Desk to refresh](power-platform.md#notify-a-role-from-power-pages) |
| Power Automate | `Event<T>` | [Add a note](#power-automate) or [queue a notification](#order-changes) |
| Third-party service | `Event<T>` | [Record a signed shipment](../../samples/Sample.Host/Integration/Erp.cs) or [notify a role](#order-changes) |

A caller can send any event registered under its name. Give each system its own credential, sites and handlers.
Choose job names, Dataverse actions and destinations in server code.

## Incoming calls

Register a [caller and its events](../contracts.md#incoming-calls) with an API key, an Entra ID token, Standard Webhooks
or an HMAC signature. This standalone example uses an API key for `order.paid`. The [sample host](../../samples/Sample.Host/Integration/Erp.cs)
already uses the caller name `erp` for signed `order.shipped` events. Use a separate caller name if you need both.

```csharp
var erp = p.Caller("erp", CallerSignIn.ApiKey("x-api-key")).OnSites("customers");
erp.Event<OrderPaid>("order.paid")
    .EventId(input => input.PaymentId)
    .Handle((context, input, cancel) => context.Live.ChangedAsync("order", input.OrderId, cancel));

p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());

public sealed record OrderPaid(Guid OrderId, [StringLength(200)] string PaymentId);
```

Generate a random key of at least 32 characters. Give the key to the sender. In the backend, set
[`Portaqor__Callers__erp__KeyHashes__0`](../contracts.md#callers) to `sha256:<hex digest>` using the
SHA-256 digest of that key. The sender posts the key in the header.

```http
POST /v1/hooks/erp/order.paid
Content-Type: application/json
x-api-key: <key>

{"orderId":"00000000-0000-4000-8000-000000000001","paymentId":"payment-42"}
```

A `202` response confirms receipt. Use the returned `reference` to [track the job](operations.md#follow-a-job)
and check whether it succeeded.

On timeout or `503`, retry with the same `paymentId` and respect `Retry-After`. By default, sending
`payment-42` again returns the original reference for 30 days. Give each new payment a new ID.
Workers can repeat [interrupted steps](jobs.md#write-a-safe-handler), so the receiving system must also
recognize repeated changes.

## Dataverse webhooks

1. The [sample host](../../samples/Sample.Host/Integration/Background.cs) registers `dataverse` for the primary environment
   when you set `Portaqor__Callers__dataverse__KeyHashes__0` to the [key hash](#incoming-calls).
   It uses `CallerSignIn.ApiKey("x-portaqor-key")` and `DataverseTableEvent("case-changed", "smp_case")` to
   refuse a webhook sent to the wrong table.
2. In the
   [Plug-in Registration Tool](https://learn.microsoft.com/power-apps/developer/data-platform/register-web-hook), register
   the webhook `https://<backend>/v1/hooks/dataverse/case-changed` with the authentication type **HttpHeader**,
   header `x-portaqor-key` and the original key. Dataverse calls port 443 only.
3. Register an asynchronous step for each of Create, Update and Delete. A synchronous step can roll back the user's change.
4. Do not register a step for `UpdateMultiple` beside `Update`, or a change can arrive twice.

The handler gets the row ID and changed column names. Read the row again for current values.

By default, Portaqor ignores direct calls from the pages or jobs application user at depth 1. For both row
and action webhooks it returns `202` with a fresh reference but stores no event or job. A downstream plug-in
change at depth 2 still arrives. Changes made with `"ActAs": "PortalUser"` can also arrive. If you set
`ignoreOwnChanges: false`, make sure your handler cannot trigger itself.

Dataverse retries only after 502, 503 or 504. Add a [catch-up](#catch-up) to recover missed row changes.

## Custom APIs and plug-ins

Use `smp_RequestReview` when you trust the **system** to request a review. To check the initiating
Dataverse user's access again in the worker, use [`smp_SubmitReview` from Power Apps](power-platform.md).

The [system review sample](../../samples/Sample.Host/Integration/OrderReview.cs) accepts one order ID and one request ID.
It starts the system job `order.review` in a saved step. The job checks the caller again and calls
`ExecuteAsync<None>("smp_ReviewOrder", ...)` as the jobs application user. The [Dataverse solution](../../deploy/dataverse-solution/README.md)
provides security roles only. To use the example, define two [global actions](https://learn.microsoft.com/power-apps/developer/data-platform/custom-api)
with required `Guid` parameters `OrderId` and `RequestId`.

1. For `smp_RequestReview`, allow **Async Only** processing steps. Restrict who can execute the action and check
   access to the order in Dataverse. Portaqor sees the registered system as the originator.
2. Implement `smp_ReviewOrder` to perform the work and remember each `RequestId` with its result. A lost reply can
   lead to a second attempt. Grant the jobs user permission to execute this action.

The [review job](../../samples/Sample.Host/Integration/OrderReview.cs) uses `Rule.Callers("plugin", "reviews")`.
This checks the sending system. The job uses `WithoutRecord`, so it relies on your action to authorize
the requested order. A contact ID in the payload cannot grant access.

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

The sample includes a [connector definition](../../deploy/power-automate/portaqor.swagger.json) and a
[backend handler](../../samples/Sample.Host/Integration/Flow.cs). Create the cloud flow in Power Automate.
The default Docker sample leaves the `flow` caller disabled. On a host reachable by your flow,
[set up the comment key](../../deploy/power-automate/README.md#the-sample-comment-key) before configuring
`Portaqor__Callers__flow__KeyHashes__0`. [Import the connector](../../deploy/power-automate/README.md#custom-connector-with-an-api-key),
then choose **Send an event**, caller `flow`, event `case.note`,
and set **Event ID** under advanced options. Send `{"caseId":"<case GUID>","text":"Ready for collection"}`.
The worker writes a comment and tells authorized pages to refresh.

### Verify delivery from both systems

A 202 response confirms that Portaqor accepted the event. Check the worker's effect separately.

- **Dataverse**. Create a test row, change a filtered column twice, then delete the row. Check
  the asynchronous system jobs and compare the message, row ID and changed columns in your
  handler with the actions you took. The two updates are distinct events even if the values
  match. A delete need not include changed columns.
- **Power Automate**. In the flow run history, compare the connector's response reference with
  the comment the worker saved. Repeat the same event ID and body during the retention period.
  Expect the original reference and one comment. Use a fresh event ID for a new comment.

In the [1.1.2 live checks](https://github.com/maksii/portaqor/pull/6), the four Dataverse messages
produced four distinct references. Two runs of a cloud flow through the custom connector returned
the same reference. The test handler saved the note once and the row version stayed unchanged on
the second delivery.

### Order changes

The [order alert sample](../../samples/Sample.Host/Integration/OrderAlerts.cs) lets three systems start
the same job. Configure just the callers you need on the sample host. Each has a separate credential.

| Sender | Address | Sign-in and event ID |
| --- | --- | --- |
| Power Automate | `/v1/hooks/orderflow/order.changed` | [Connector key](../../deploy/power-automate/README.md#custom-connector-with-an-api-key) in `x-api-key`, ID in the body |
| Third-party API or HTTP action | `/v1/hooks/flowapp/order.changed` | [Application token](../../deploy/power-automate/README.md#http-action-with-an-entra-id-token), ID in the body |
| Signed webhook | `/v1/hooks/warehouse/order.changed` | [Standard Webhooks](../contracts.md#incoming-calls) with `Portaqor__Callers__warehouse__Secrets__0`, ID in `webhook-id` |

Send `{"number":"SO-1001","eventId":"change-42"}` by POST. For the signed webhook, send
`{"number":"SO-1001"}` and configure the provider's [signing secret](../contracts.md#callers).
Use the Standard Webhooks headers `webhook-id`, `webhook-timestamp` and `webhook-signature`.
Sign the exact body with the delivery ID and timestamp. Use one sender per
change. Different caller names have independent event IDs.

Here is the API key registration for your own host. `Starts` fixes the destination in code and maps the
event to the job input. This job only needs to tell the Order Desk to check for changes.

```csharp
p.Caller("orderflow", CallerSignIn.ApiKey("x-api-key")).OnSites("customers")
    .Event<FlowOrder>("order.changed").EventId(change => change.EventId)
    .Starts("orders.notify", _ => None.Value);

p.Message<OrdersChanged>("orders.changed");
p.Job<None, None>("orders.notify").WithoutRecord("The notice contains no order data.")
    .OnSites("customers").Allow(Rule.Callers("orderflow"))
    .Handle(async (context, _, cancel) =>
    {
        var audience = new LiveAudience(roles: ["Order Desk"]);
        await context.StepAsync("notify", (_, stop) => context.Live.SendAsync(audience, new OrdersChanged(), stop), cancel);
        return None.Value;
    });

public sealed record FlowOrder([StringLength(20, MinimumLength = 1)] string Number, [StringLength(200)] string EventId);
public sealed record OrdersChanged;
```

Use a role from your site in place of `Order Desk`. Keep the job name, recipients and message content under
server control. The mapping above discards all order details. For a record check, pass the target in the
job input and combine `Rule.Callers` with a [custom rule](../contracts.md#custom-rules) using `Rule.All`.
The evaluator can check `question.Input` and, for an `OnRecord` target, `question.RecordId`.
Pages read order details under the contact's permissions.

To test locally without Power Automate, use the [sample](try.md#start) on its default ports.

1. Supply `Portaqor__Callers__orderflow__KeyHashes__0` to both `host-a` and `host-b` in a Compose override.
2. Open [Orders](../../samples/environment/pages/sample-orders.js) as `ada` and `bram` on the customers site
   in separate browser sessions.
3. Send the POST from a trusted local client with the original key in `x-api-key` to
   `http://127.0.0.1:8100/v1/hooks/orderflow/order.changed`. Only Ada has the `Order Desk` role and sees the notice.
4. In [Jobs](operations.md#follow-a-job), check the event job and `orders.notify` under the returned reference.
   Retry the same event ID and check that the duplicate count increases without a second job or notice.

Live notices reach connected readers. Keep any outstanding work in your application so readers can find it after reconnecting.

## Catch-up

Use a catch-up to reconcile rows when a webhook never arrives. It reads table changes, so it cannot replay
a missing custom API request or reconstruct every intermediate edit.

1. Check the table before enabling change tracking in Dataverse. **You cannot turn it off again.**
2. Register [`p.CatchUp`](../contracts.md#catch-up) with the columns to read and a schedule. The
   [order sample](../../samples/Sample.Host/Integration/Background.cs) checks every 15 minutes and sends a notice
   for each changed or deleted ID to subscribers of the `order` scope. The [Orders page](../../samples/environment/pages/sample-orders.js)
   follows import jobs and page visits. To receive row notices, adapt the [case subscription](live-updates.md#follow-a-case)
   using scope `order` and the order ID as the key.
3. Find `catchup:<name>` on the [staff page](operations.md#follow-a-job). Expect the first run to read
   the whole table. After it finishes, change a test row and check that the next run picks it up.

If you keep a copy of the table, handle both kinds of read. An incremental read lists deleted IDs.
A full read lists the rows that still exist. Compare your copy against **all** pages of that full read
before removing missing rows. An expired position or a change of Dataverse organization can trigger
another full read. A retry can deliver the same page twice.

## Calls going out

Register a [service](../contracts.md#outgoing-calls) and configure its [address and secrets](../contracts.md#services).
Call it from a job step, and send `step.IdempotencyKey` in the `Idempotency-Key` header with every change.
The [sample ERP integration](../../samples/Sample.Host/Integration/Erp.cs) accepts incoming `order.shipped`
events using `Callers:erp:Secrets`. That credential is independent of the outgoing `Services:erp` settings
used to [request prices](#read-an-order-price).

## Outgoing webhooks

Register [message types](../contracts.md#outgoing-webhooks) and set the [receivers](../contracts.md#webhook-endpoints).
Messages are signed as [Standard Webhooks](https://github.com/standard-webhooks/standard-webhooks) and by default tried up to 10
times over about three days, with the same ID. For a receiver that must never get an automatic retry, set `Attempts` to 1.
For short-lived notifications, set `MaxAge` and choose a `RetryDelay` that fits inside that time.
A receiver that keeps failing is paused until staff resume it on the
[staff page](operations.md#the-staff-page).
