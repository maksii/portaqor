# <img src="docs/images/mark.svg" width="32" height="32" align="absmiddle" alt=""> Portaqor

[![Checks on main](https://img.shields.io/github/actions/workflow/status/maksii/portaqor/checks.yml?branch=main&label=checks&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/actions/workflows/checks.yml?query=branch%3Amain)
[![Latest stable release](https://img.shields.io/github/v/release/maksii/portaqor?label=stable&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/releases/latest)
[![MIT license](https://img.shields.io/github/license/maksii/portaqor?labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/blob/main/LICENSE)

**Call an ERP or internal API from Microsoft Power Pages through your own .NET backend.**
Portaqor lets you show customers live prices without copying them into Dataverse. Combine portal
permissions with your own C# rules, keep API keys on the server and choose exactly what the page receives.

[Documentation](https://maksii.github.io/portaqor/) · [Build your first operation](docs/guides/tutorial.md) ·
[Try it locally](docs/guides/try.md)

![Portaqor verifies the Power Pages ID token and checks access before the handler calls the ERP.](.github/request.svg)

## Run the sample

```bash
docker compose -f deploy/compose.yml up -d --wait
```

Open [Orders](http://127.0.0.1:8101/orders) and sign in as `ada`. [Look up a price and trace a denied request](docs/guides/integrations.md#read-an-order-price)
using the local Power Pages, Dataverse and ERP simulators. You don’t need a Microsoft account.

## Build your backend

[Connect a .NET 11 host](docs/guides/installation.md) to Dataverse and PostgreSQL 16 or later.
Identify contacts with the [Power Pages OAuth 2.0 implicit grant flow](docs/guides/implicit-grant.md).

- [Call an internal API](docs/guides/implicit-grant.md#call-an-external-service) using the signed-in contact’s ID.
- [Run an import](docs/guides/jobs.md) that continues after the customer closes the tab.
- [Refresh a case when it changes](docs/guides/live-updates.md) or [notify one active tab](docs/guides/live-updates.md#notify-one-active-tab) across devices.
- [Request an order review from Power Apps](docs/guides/power-platform.md) through a Dataverse plug-in.

[JavaScript client](src/client/README.md) · [.NET reference](docs/contracts.md) · [Architecture](docs/architecture.md) ·
[Security](docs/guides/security.md)

Version <!--version-->1.1.0<!--/--> · [Stable release](https://github.com/maksii/portaqor/releases/latest) ·
[Changelog](CHANGELOG.md) · [Contribute](CONTRIBUTING.md) · [Report a vulnerability](SECURITY.md) · [MIT license](LICENSE)

Portaqor is an independent project, not affiliated with or endorsed by Microsoft.
Power Pages, Dataverse, Entra and Azure are trademarks of the Microsoft group of companies.
