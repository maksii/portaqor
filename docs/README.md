<!--home:intro-->

<!--home:hero-->

# A .NET backend for **Power Pages**

Call an ERP or internal API without copying its data into Dataverse. Portaqor verifies the
[Power Pages ID token](guides/implicit-grant.md) and checks access to each operation before your
C# handler runs. Service credentials stay on your server.

<!--home:actions-->

[Try it locally](guides/try.md) [Connect your portal](guides/installation.md)

<!--/home-->

[Version <!--version-->1.1.0<!--/-->](../CHANGELOG.md) · [MIT License](../LICENSE) · [How it works](architecture.md)

<!--/home-->

<!--home:figure-->

![For an order price, Portaqor checks access to the Dataverse order and calls the ERP directly from your .NET backend.](images/landing-order.svg)

<!--/home-->

<!--/home-->

<!--home:guides-->

## Build with Portaqor

- **[Call an external service](guides/implicit-grant.md#call-an-external-service)** Use a web role to decide who can read data from your API.
- **[Stream live updates](guides/live-updates.md#follow-a-case)** Refresh an open case when another user saves a change.
- **[Send a notification](guides/live-updates.md#notify-one-active-tab)** Send a reminder to one active tab per contact, even across devices.
- **[Run a background job](guides/jobs.md)** Keep an import running after the page closes and resume it after a failure.
- **[Connect Power Apps](guides/power-platform.md)** Request an order review from a canvas or model-driven app through Dataverse.
- **[Use the staff dashboard](guides/operations.md#read-the-dashboard)** Check service health, spot queue delays and trace a failed request by reference.

[All guides](guides/README.md) · [Permissions](guides/permissions.md) · [Files](guides/files.md) · [Active forms](guides/presence.md) · [Webhooks and Power Automate](guides/integrations.md)

<!--/home-->

<!--home:example-->

<!--home:setup-->

## Look up an order price

[Start the Docker sample](guides/try.md#start) and sign in as `ada` at
`http://127.0.0.1:8101/orders`. Run this in the browser console.

<!--/home-->

<!--home:code-->

```js
const { portaqor } =
  await import('/sample.js');
const orderId =
  '04de4000-0000-4000-8000-' +
  '000000000001';
await portaqor.run(
  'order.price', { orderId }
);
```

The [C# operation](../samples/Sample.Host/Integration/Erp.cs) requires both permission to read the order
and the ERP’s approval to show prices for that account.

<!--/home-->

<!--home:result-->

For **SO-1001** you’ll get `{ amount: 501 }`. Change the last digit of the order ID to `3` and run it
again. That order belongs to another account, so the call fails with `403 denied`.

[Trace the denied request](guides/integrations.md#find-the-denied-request)

<!--/home-->

<!--/home-->

<!--home:more-->

[Build your first service](guides/tutorial.md) · [Browser client](../src/client/README.md) · [.NET reference](contracts.md) · [Configuration](contracts.md#configuration) · [Troubleshooting](guides/troubleshooting.md)

<!--/home-->

Portaqor is an independent project, not affiliated with or endorsed by Microsoft. Power Pages, Dataverse, Entra and Azure are
trademarks of the Microsoft group of companies.
