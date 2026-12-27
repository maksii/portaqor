<!--home:intro-->

<!--home:hero-->

# Securely call any service from **Power Pages**

Your own .NET backend calls an ERP or internal API without using Dataverse as a proxy. Portaqor verifies the
ID token from the Microsoft Power Pages [OAuth 2.0 implicit grant flow](guides/implicit-grant.md)
to identify the signed-in contact, then checks permissions for each operation. Your business logic and service
credentials stay on the server.

[Try it locally](guides/try.md) [Connect your portal](guides/installation.md)

[Version <!--version-->1.1.0-rc.2.dev<!--/-->](../CHANGELOG.md) · [MIT License](../LICENSE)

<!--/home-->

<!--home:figure-->

![Power Pages calls a named operation on your .NET backend. Portaqor checks access. Your handler can call an ERP, an internal API or Dataverse.](images/portal-call.svg)

<!--/home-->

<!--/home-->

<!--home:example-->

<!--home:client-->

## Count open orders

Add `orders.summary` to your own backend to show a customer their open order count.
The [browser client](../src/client/README.md#call-an-operation) adds the portal token.

```js
const { openOrders } =
  await api.run('orders.summary', {});
```

Portaqor checks the **Order Desk** web role on the `customers` site. Your handler gets the contact ID from the verified identity.
The server selects the ERP address and adds the API key. The page receives only the count.

In the Docker sample, [look up a price in a simulated ERP](guides/integrations.md#read-an-order-price) with `order.price`.

[Connect an external service](guides/implicit-grant.md#call-an-external-service)

<!--/home-->

<!--home:backend-->

```csharp
p.Service("erp", ServiceSignIn.ApiKey("x-api-key"));

p.Operation<None, OrderSummary>("orders.summary")
    .WithoutRecord("The caller's ERP order count.")
    .OnSites("customers")
    .Allow(Rule.Roles("Order Desk"))
    .ReadOnly()
    .Handle(async (context, _, cancel) =>
    {
        var id = context.Originator.ContactId!.Value;
        var summary = await context.Service("erp")
            .GetFromJsonAsync<OrderSummary>(
                $"orders/{id:D}/summary", cancel);
        return summary ?? throw new InvalidOperationException(
            "Missing order summary.");
    });

public sealed record OrderSummary(int OpenOrders);
```

<!--/home-->

<!--/home-->

<!--home:guides-->

## Guides

- **[Permissions](guides/permissions.md)** Decide which records a contact can read or change.
- **[Background jobs](guides/jobs.md)** Run an import after the user closes the page.
- **[Live updates](guides/live-updates.md)** Refresh an open case when someone edits it.
- **[Files](guides/files.md)** Upload and download Dataverse attachments.
- **[Integrations](guides/integrations.md)** Call an ERP, receive a webhook or run a Power Automate flow.
- **[Staff page](guides/operations.md)** Find a failed request by its reference number.

[Build your first service](guides/tutorial.md) · [All guides](guides/README.md) · [How it works](architecture.md) · [Configuration](contracts.md#configuration) · [Troubleshooting](guides/troubleshooting.md)

<!--/home-->

Portaqor is an independent project, not affiliated with or endorsed by Microsoft. Power Pages, Dataverse, Entra and Azure are
trademarks of the Microsoft group of companies.
