# <img src="docs/images/mark.svg" width="32" height="32" align="absmiddle" alt=""> Portaqor

[![Checks on main](https://img.shields.io/github/actions/workflow/status/maksii/portaqor/checks.yml?branch=main&label=checks&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/actions/workflows/checks.yml?query=branch%3Amain)
[![Latest stable release](https://img.shields.io/github/v/release/maksii/portaqor?label=stable&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/releases/latest)
[![MIT license](https://img.shields.io/github/license/maksii/portaqor?labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/blob/main/LICENSE)

**Build a .NET backend for Power Pages and Power Apps.** Use C# to work with Dataverse and
[call external APIs](docs/guides/integrations.md#call-an-external-api-from-power-pages) without exposing service credentials to the browser.

Portaqor verifies the ID token issued by Power Pages through the [OAuth 2.0 implicit grant flow](docs/guides/implicit-grant.md).
Each operation checks [portal permissions or your own access rules](docs/guides/permissions.md) before your handler runs.

[Documentation](https://maksii.github.io/portaqor/) · [Build your first service](docs/guides/tutorial.md) ·
[Connect your site](docs/guides/installation.md)

## Install the packages

| Package | Run in | Command |
| --- | --- | --- |
| [Portaqor](https://www.nuget.org/packages/Portaqor) | .NET 11 web project | `dotnet add package Portaqor` |
| [Portaqor.Admin](https://www.nuget.org/packages/Portaqor.Admin) | Same project, for the optional staff dashboard | `dotnet add package Portaqor.Admin` |
| [Portaqor.Testing](https://www.nuget.org/packages/Portaqor.Testing) | [Test project](docs/guides/testing.md) of your application | `dotnet add package Portaqor.Testing` |
| [Portaqor.Tool](https://www.nuget.org/packages/Portaqor.Tool) | [Local start](docs/guides/paqvilo.md#start-everything-with-one-command) with a simulator | `dotnet tool install Portaqor.Tool` |
| [portaqor](https://www.npmjs.com/package/portaqor) | Browser app with a bundler | `npm install portaqor` |

Keep all NuGet packages at the same version. See [installation](docs/guides/installation.md#6-your-host)
for pinned versions and signed downloads. For plain Power Pages forms, use [self-hosted scripts or the CDN](docs/guides/browser-integration.md#cdn-or-self-hosting).

## Try live updates locally

Run the [sample service desk](docs/guides/try.md) from the repository root with Docker Compose.
It simulates Power Pages and Dataverse without a Microsoft account.

```bash
docker compose -f deploy/compose.yml up -d --wait
```

1. Open [Cases](http://127.0.0.1:8101/cases) as `ada`. Choose **New case**, share it with **Fernhollow North**, enter a title and save.
2. In a private window, sign in as `bram` and open the same case.
3. Change the description as `ada` and save. Bram sees the change without refreshing the page.

The sample uses HTTP streaming. To use WebSockets, [add SignalR](docs/guides/signalr.md) to the host and
select it in the browser client. You can run the hub locally or connect it to Azure SignalR Service.

## Connect your apps

- Add [Power Pages JavaScript](docs/guides/browser-integration.md#plain-power-pages) to a form or use the typed client in a
  [Power Pages single-page application](docs/guides/browser-integration.md#typed-javascript-apps).
  [Power Apps code apps](docs/guides/browser-integration.md#power-apps-code-apps) need a Power Pages ID token for signed-in calls.
- Trigger a [Dataverse plug-in](samples/DataversePlugin/README.md) from a
  [model-driven app with JavaScript](samples/power-platform/model-driven/README.md)
  or a [canvas app with Power Fx](samples/power-platform/canvas/README.md) to start a [background job](docs/guides/jobs.md).
- Add a case note from [Power Automate](deploy/power-automate/README.md) or
  [notify a web role](docs/guides/power-platform.md#notify-a-role-from-power-pages) from Power Pages Server Logic.
- Monitor service health and queue delays on the [staff dashboard](docs/guides/operations.md#read-the-dashboard).
  [Trace a failed request](docs/guides/operations.md#logs-and-the-reference-number) by its reference number.

[JavaScript client](src/client/README.md) · [.NET reference](docs/contracts.md) · [Architecture](docs/architecture.md) ·
[Security](docs/guides/security.md) · [Troubleshooting](docs/guides/troubleshooting.md)

Version <!--version-->1.1.2<!--/--> · [Stable release](https://github.com/maksii/portaqor/releases/latest) ·
[Changelog](CHANGELOG.md) · [Contribute](CONTRIBUTING.md) · [Report a vulnerability](SECURITY.md) · [MIT license](LICENSE)

Portaqor is an independent project, not affiliated with or endorsed by Microsoft.
Power Pages, Dataverse, Entra and Azure are trademarks of the Microsoft group of companies.
