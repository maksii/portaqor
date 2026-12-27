# Start a job from Power Platform

An employee can request a review from Power Apps. A Dataverse plug-in sends the order ID to your
.NET backend. The job alerts Order Desk members following that order in Power Pages.
For a list refresh after a portal edit, use [Server Logic](#notify-a-role-from-power-pages).

## Request a review from Power Apps

1. In a test environment, [install the Dataverse plug-in](../../samples/DataversePlugin/README.md).
   Choose the synchronous `smp_SubmitReview` action for an existing order. Register the step as
   [Calling User](https://learn.microsoft.com/power-apps/developer/data-platform/impersonate-a-user).
   Give the plug-in its own [managed identity](https://learn.microsoft.com/power-platform/admin/set-up-managed-identity)
   or put a dedicated API key in the step's **Secure Configuration**. Configure the `workforce`
   [caller](../contracts.md#callers) on every host.
2. Add the [JavaScript command in a model-driven app](../../samples/power-platform/model-driven/README.md)
   or the [Power Fx button in a canvas app](../../samples/power-platform/canvas/README.md). Both pass only `OrderId`
   and `RequestId`. If you use an instant flow, have each [run-only user supply the Dataverse connection](https://learn.microsoft.com/power-automate/create-team-flows#share-a-cloud-flow-with-run-only-permissions).
   A shared connection identifies its own account.
3. Submit an open order you own. If the reply is lost, retry as the same user with the same two IDs.
   Look up the returned `Reference` in [Jobs](operations.md#follow-a-job). Expect both
   `hook:workforce:order.review` and `workforce.review` to succeed.
4. Repeat as a colleague who can read the order but doesn't own it. The plug-in can still return a
   receipt. The worker denies the event before it starts `workforce.review`.

To request a review after each new order commits, use the plug-in's asynchronous `Create` step instead.
Check delivery in Dataverse **System Jobs**. A button click would submit a separate request.

## Adapt the job

![The plug-in credential identifies the workforce system. The job checks the asserted Dataverse user against the order owner. Only authorized Order Desk subscribers receive a notice.](../images/power-platform.svg)

The plug-in reads the order as the initiating user and adds `OrganizationId` and `InitiatingUserId`
from the execution context. **Anyone with the plug-in credential can assert a Dataverse user.**
The authenticated system `workforce` remains the originator of both jobs. The user ID never
identifies a portal contact.

In the [sample host](../../samples/Sample.Host/Integration/OrderReview.cs), `ReviewSubmitted` implements
[`IDataversePluginEvent`](../contracts.md#dataverse-plug-in-events). Match the plug-in's JSON property
names when you define your own input. Choose the event and job names in server code. This example
uses the plug-in's managed identity for one site.

```csharp
p.Caller("workforce", CallerSignIn.OAuth()).OnSites("customers")
    .DataversePlugin<ReviewSubmitted>("order.review")
    .Starts("workforce.review");

public sealed record ReviewSubmitted(
    [property: JsonPropertyName("OrganizationId")] Guid OrganizationId,
    [property: JsonPropertyName("InitiatingUserId")] Guid InitiatingUserId,
    [property: JsonPropertyName("OrderId")] Guid OrderId,
    [property: JsonPropertyName("RequestId")] Guid RequestId) : IDataversePluginEvent;
```

The job combines `Rule.Callers("workforce")` with `Rule.Custom<OpenOrderOwner>()`. Before queuing
the job and on each attempt, the evaluator reads Dataverse as the jobs application user. It checks
that the initiating user is an enabled Entra user with read-write access mode who owns the active, open
order. Replace that check with your own [row policy](../contracts.md#custom-rules).

On the portal, [mount the Order Desk listener](../../samples/power-platform/model-driven/README.md#show-the-notice-in-power-pages)
on the order form. It subscribes to `order.review.requested` for that order. The notice carries no
order data. Read the details with the recipient's permissions.

## Notify a role from Power Pages

Use the [Server Logic example](../../samples/power-platform/server-logic/README.md) to let an Order Desk
member request a list refresh after saving an order. Power Pages checks the role and row access.
The server script reads a dedicated key from a [Key Vault-backed site setting](https://learn.microsoft.com/power-pages/configure/environment-variables-for-site-settings)
and sends [`order.changed`](integrations.md#order-changes) as `orderflow`. Reserve that caller for
the site or register a separate one if a flow already uses it.

The `orders.notify` job sends a role-wide hint. For work that must recheck the initiating contact's
permissions, [start the job from the portal client](jobs.md#start-a-job-from-a-page) instead.
