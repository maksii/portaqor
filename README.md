# Portaqor

Portaqor is a .NET library for the backend of a Power Pages site: it checks who calls and what they may do before your code runs.

Version <!--version-->1.0.0<!--/-->. [Documentation website](https://maksii.github.io/portaqor/)

## What you get

- [Operations](docs/guides/tutorial.md): your pages call typed .NET handlers by name.
- [Permissions](docs/guides/permissions.md): the portal's web roles and table permissions are checked.
- [Jobs](docs/guides/jobs.md): long work goes on after the page is closed.
- [Live updates](docs/guides/live-updates.md): open pages see changes without loading again.
- [Files](docs/guides/files.md) and [integrations](docs/guides/integrations.md): attachments, imports and webhooks.
- [Staff page](docs/guides/operations.md): jobs, problems, warnings and the audit.

## Start

You need .NET 11. A real service also needs PostgreSQL.

1. [Try the sample portal](docs/guides/try.md) on your computer, without a Microsoft account.
2. [Build your first service](docs/guides/tutorial.md).
3. [Set it up](docs/guides/installation.md) on your own portal.

Then: [all guides](docs/guides/README.md), [reference](docs/contracts.md), [browser client](src/client/README.md),
[how it works](docs/architecture.md), [security](docs/guides/security.md), [performance](docs/performance.md) and
[contributing](CONTRIBUTING.md).

## License

[MIT](LICENSE). Portaqor is an independent project, not affiliated with or endorsed by Microsoft. Power Pages, Dataverse, Entra
and Azure are trademarks of the Microsoft group of companies.
