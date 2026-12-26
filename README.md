# Portaqor

Portaqor is a .NET library for the backend of a Power Pages site: it checks who calls and what they may do before your code runs.

Version <!--version-->1.1.0-rc.2<!--/-->. [Documentation website](https://maksii.github.io/portaqor/)

## What you get

- Call typed [operations](docs/guides/tutorial.md) to create, read, update and delete Dataverse rows.
- Use [portal permissions, your own rules or both](docs/guides/permissions.md).
- Start [jobs](docs/guides/jobs.md) from a page, a schedule or an incoming event. Work continues when the page closes.
- Send [live updates](docs/guides/live-updates.md) to others on the same page or a maintenance notice to the whole site.
- Attach [files](docs/guides/files.md) and [connect](docs/guides/integrations.md) Dataverse, Power Automate and other services.
- Track running jobs, investigate failures and retry work on the [staff page](docs/guides/operations.md).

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
