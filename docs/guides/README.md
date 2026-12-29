# Guides

## Start here

- [Try the sample in Docker](try.md). Sign in as two contacts and see a case change in both windows.
- [Build your first .NET service](tutorial.md). Write a case list, an update and a job against simulated Power Pages
  and Dataverse. Both local guides work without a Microsoft account.
- [Connect Power Pages to your .NET backend](installation.md). Configure a development site and make a signed-in call.
- [Call an external service from Power Pages](implicit-grant.md). Use the OAuth 2.0 implicit grant flow to identify
  the caller and keep the API key and business rules on your server.

## Build your application

| Guide | What you'll do |
| --- | --- |
| [Permissions](permissions.md) | Restrict rows by portal permissions, a path through your tables or your own policy |
| [Jobs](jobs.md) | Keep work running after the page closes |
| [Live updates](live-updates.md) | Notify contacts, web roles or form viewers in every tab or [one active tab](live-updates.md#notify-one-active-tab) |
| [SignalR](signalr.md) | Choose a self-hosted hub or Azure SignalR Service for WebSocket delivery |
| [Active pages and forms](presence.md) | Find open forms and count distinct contacts across tabs and instances |
| [Browser integration](browser-integration.md) | Mount a form with the classic script or the typed module for code apps |
| [Files](files.md) | Handle attachments and imports |
| [Integrations](integrations.md) | Connect webhooks, Power Automate and other systems |
| [Power Platform](power-platform.md) | Request a review from a model-driven or canvas app, or notify a role from Power Pages Server Logic |
| [Test your application](testing.md) | Run operations, jobs and live updates against fakes in your own tests |
| [Local testing with Paqvilo](paqvilo.md) | Test against simulated portals and Dataverse |

## Run the service

- Before launch, review [costs](cost.md), [security](security.md) and [personal data](personal-data.md).
- [Monitor the service](operations.md) and [diagnose failures](troubleshooting.md).
- [Replace a certificate or secret](certificate-replacement.md), [back up and restore PostgreSQL](backup-and-restore.md)
  or [upgrade Portaqor](upgrade.md).
