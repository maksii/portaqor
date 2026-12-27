# <img src="docs/images/mark.svg" width="32" height="32" align="absmiddle" alt=""> Portaqor

[![Checks on main](https://img.shields.io/github/actions/workflow/status/maksii/portaqor/checks.yml?branch=main&label=checks&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/actions/workflows/checks.yml?query=branch%3Amain)
[![Latest stable release](https://img.shields.io/github/v/release/maksii/portaqor?label=stable&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/releases/latest)
[![MIT license](https://img.shields.io/github/license/maksii/portaqor?labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/blob/main/LICENSE)

**Securely call any service from Microsoft Power Pages through your own .NET backend.**
You write the business logic in C#. Your handler calls an ERP or an internal API directly, without using
Dataverse as a proxy. Service credentials stay on the server.

Portaqor’s browser client gets an ID token from Power Pages through the
[OAuth 2.0 implicit grant flow](docs/guides/implicit-grant.md). On the server, Portaqor validates the token with
your site’s public keys to identify the signed-in contact. It checks the operation’s access rule before your handler runs.

**[Read the documentation](https://maksii.github.io/portaqor/)** ·
[Call an external service](docs/guides/implicit-grant.md#call-an-external-service) ·
[Try the sample](docs/guides/try.md) · [Connect your site](docs/guides/installation.md)

![The page sends a Power Pages ID token. Portaqor checks identity and permissions in your .NET backend. Your handler calls the ERP or internal API using server-side credentials.](.github/request.svg)

## Look up a price in an ERP

[Run the sample service desk](docs/guides/try.md) with Docker Compose. It pulls [Paqvilo Mirage](docs/guides/paqvilo.md)
to simulate Power Pages and Dataverse. The sample includes a simulated ERP. You don't need a Microsoft account.

Open `http://127.0.0.1:8101/orders`, sign in as `ada` and run this in the browser console on that page.

```js
const { portaqor } =
  await import('/sample.js');
const orderId =
  '04de4000-0000-4000-8000-' +
  '000000000001';
const price = await portaqor.run(
  'order.price', { orderId }
);
console.log(price.amount);
```

Ada sees `501` for order **SO-1001**. Open the same page in a private window, sign in as `petra` and run the
same call. The backend rejects it with `403 denied`. If the response includes a `reference`,
[find the denied request on the staff page](docs/guides/integrations.md#find-the-denied-request).

The page sends an order ID to a named operation. The [C# code](samples/Sample.Host/Integration/Erp.cs)
checks the portal’s table permissions and asks the ERP whether it can share prices for that account.
The handler reads the order number from Dataverse and requests the price from the ERP.
You configure the [service URL and API key](docs/contracts.md#services) on the server.

If all your business data lives in the ERP, [authorize the call by web role](docs/guides/implicit-grant.md#call-an-external-service).
Portaqor still checks the contact and roles in Dataverse. You don't need a Dataverse business table.

## Build your backend

The [tutorial](docs/guides/tutorial.md) walks through a .NET 11 service and a page that follows case updates.
For a real site, [configure token issuance in Power Pages](https://learn.microsoft.com/power-pages/security/oauth-implicit-grant-flow)
and [connect your service](docs/guides/installation.md) to Dataverse and PostgreSQL 16 or later.

- [Run a background job](docs/guides/jobs.md) so an import can finish after the user closes the tab.
- [Notify contacts or web roles](docs/guides/live-updates.md#notify-contacts-and-web-roles) across the site
  or on a specific form. Choose between updates in every tab and a [notification in one active tab](docs/guides/live-updates.md#notify-one-active-tab)
  per signed-in contact, even across devices.
- [Count viewers and find active forms](docs/guides/presence.md). Start with a
  [plain JavaScript form or a typed component](docs/guides/browser-integration.md) that handles edits and refreshes.
- [Self-host the client or load it from jsDelivr](docs/guides/browser-integration.md#cdn-or-self-hosting).
  Add [browser notifications and badges](src/client/README.md#browser-notifications) only where you need them.
- [Authorize a server-side write](docs/guides/permissions.md#write-a-row-the-contact-cannot-access-in-power-pages)
  when the contact can read the case but cannot update its parent.
- [Attach files](docs/guides/files.md) to Dataverse records or [connect a Power Automate flow](docs/guides/integrations.md).
- [Check the staff dashboard](docs/guides/operations.md#read-the-dashboard) for current activity, service health
  and queue delays. Find a failed request using the reference number the user saw.

[Browser client](src/client/README.md) · [.NET reference](docs/contracts.md) · [Architecture](docs/architecture.md) ·
[Security](docs/guides/security.md) · [Troubleshooting](docs/guides/troubleshooting.md)

## Releases and support

This source targets <!--version-->1.1.0-rc.2.dev<!--/-->. A `.dev` suffix identifies an unreleased build.
[Download the latest stable release](https://github.com/maksii/portaqor/releases/latest) or read the [changelog](CHANGELOG.md).

[Report a bug](https://github.com/maksii/portaqor/issues/new) · [Report a vulnerability privately](SECURITY.md) ·
[Contribute](CONTRIBUTING.md)

[MIT license](LICENSE). Portaqor is an independent project, not affiliated with or endorsed by Microsoft.
Power Pages, Dataverse, Entra and Azure are trademarks of the Microsoft group of companies.
