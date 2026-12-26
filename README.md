# <img src="docs/images/mark.svg" width="32" height="32" align="absmiddle" alt=""> Portaqor

[![Checks on main](https://img.shields.io/github/actions/workflow/status/maksii/portaqor/checks.yml?branch=main&label=checks&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/actions/workflows/checks.yml?query=branch%3Amain)
[![Latest stable release](https://img.shields.io/github/v/release/maksii/portaqor?label=stable&labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/releases/latest)
[![MIT license](https://img.shields.io/github/license/maksii/portaqor?labelColor=14171D&color=1949E8&style=flat-square)](https://github.com/maksii/portaqor/blob/main/LICENSE)

**Add your own .NET backend to Microsoft Power Pages.** Portaqor lets JavaScript on your site call C#
handlers without asking users to sign in again.

The browser client gets an ID token from Power Pages through the
[OAuth 2.0 implicit grant flow](docs/guides/implicit-grant.md).
Portaqor validates the token against your site’s public keys to identify the contact. It then checks the operation’s
access rule before your handler runs.

**[Read the documentation](https://maksii.github.io/portaqor/)** · [Try the sample](docs/guides/try.md) ·
[Build your first service](docs/guides/tutorial.md) · [Connect your site](docs/guides/installation.md)

![The page sends a Power Pages ID token. Portaqor checks identity and permissions in your .NET backend before your handler queries the allowed rows in Dataverse.](.github/request.svg)

## Try a case search

[Run the sample service desk](docs/guides/try.md) with Docker Compose, Git and a POSIX shell (Git Bash on Windows).
[Paqvilo Mirage](docs/guides/paqvilo.md) simulates Power Pages and Dataverse locally. You don’t need a Microsoft account.

Open `http://127.0.0.1:8101/cases`, sign in as `ada` and run this in the browser console on that page.

```js
const { portaqor } =
  await import('/sample.js');
const result = await portaqor.run(
  'case.list', { search: 'Pump' }
);
console.table(result.items);
```

On a fresh sample, Ada sees **C-1001, Pump does not start**. Open the same page in a private window, sign in as
`petra` and run the same search. Petra gets an empty list.

The page sends the search term. The [C# handler](samples/Sample.Host/Cases/CaseModule.cs) defines the query
and the columns it can read.
Its `Rule.Baseline()` applies the portal’s web roles and table permissions. You can also
[write your own access rules](docs/guides/permissions.md) or combine both approaches.

## Build your backend

The [tutorial](docs/guides/tutorial.md) walks through a .NET 11 service and a page that follows case updates.
For a real site, [configure token issuance in Power Pages](https://learn.microsoft.com/power-pages/security/oauth-implicit-grant-flow)
and [connect your service](docs/guides/installation.md) to Dataverse and PostgreSQL 16 or later.

- [Run a background job](docs/guides/jobs.md) so an import can finish after the user closes the tab.
- [Send live updates](docs/guides/live-updates.md) when someone changes a case.
- [Attach files](docs/guides/files.md) to Dataverse records or [connect a Power Automate flow](docs/guides/integrations.md).
- [Find a failed request](docs/guides/operations.md) on the staff page using the reference number the user saw.

[Browser client](src/client/README.md) · [.NET reference](docs/contracts.md) · [Architecture](docs/architecture.md) ·
[Security](docs/guides/security.md) · [Troubleshooting](docs/guides/troubleshooting.md)

## Releases and support

This source targets <!--version-->1.1.0-rc.2<!--/-->. Versions with `-rc` are release candidates.
[Download the latest stable release](https://github.com/maksii/portaqor/releases/latest) or read the [changelog](CHANGELOG.md).

[Report a bug](https://github.com/maksii/portaqor/issues/new) · [Report a vulnerability privately](SECURITY.md) ·
[Contribute](CONTRIBUTING.md)

[MIT license](LICENSE). Portaqor is an independent project, not affiliated with or endorsed by Microsoft.
Power Pages, Dataverse, Entra and Azure are trademarks of the Microsoft group of companies.
