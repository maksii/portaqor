<!--home:intro-->

<!--home:hero-->

# A .NET backend for **Power Pages** and **Power Apps**

Call external APIs and work with Dataverse from your own C# handlers. On Power Pages, Portaqor
verifies the ID token from the [OAuth 2.0 implicit grant flow](guides/implicit-grant.md) and checks
your access rules. Power Apps users can start jobs through a Dataverse plug-in.

<!--home:actions-->

[Try it locally](guides/try.md) [Connect Power Pages](guides/installation.md)

<!--/home-->

[Version <!--version-->1.1.2<!--/-->](../CHANGELOG.md) · [MIT License](../LICENSE) · [How it works](architecture.md)

<!--/home-->

<!--home:figure-->

![Portaqor exchanges data with Power Pages, Power Platform, Dataverse and external APIs, and sends live notifications.](images/landing-platform.svg)

<!--/home-->

<!--/home-->

<!--home:guides-->

## Choose your integration

- **[Power Pages JavaScript](guides/browser-integration.md#plain-power-pages)** Add the classic script to a form or use the typed module in [single-page apps](guides/browser-integration.md#typed-javascript-apps). The client handles tokens, retries and reconnects.
- **[Power Apps code apps](guides/browser-integration.md#power-apps-code-apps)** Use the typed JavaScript client with your framework. For signed-in contact operations, your host supplies a Power Pages ID token.
- **[Model-driven apps](../samples/power-platform/model-driven/README.md)** Add the JavaScript web resource to a command bar. It calls a Dataverse action as the current user.
- **[Canvas apps](../samples/power-platform/canvas/README.md)** Start a job from a Power Fx button and show the user a reference they can give to support.
- **[Dataverse plug-ins](../samples/DataversePlugin/README.md)** Adapt the C# plug-in to submit work from a custom API or after Dataverse creates a record.
- **[Power Automate](guides/integrations.md#power-automate)** Use the custom connector to add a case note or send a notification from a cloud flow.

[Power Pages Server Logic](guides/power-platform.md#notify-a-role-from-power-pages) · [Webhooks](guides/integrations.md#dataverse-webhooks) · [CDN or self-hosting](guides/browser-integration.md#cdn-or-self-hosting)

<!--/home-->

<!--home:features-->

<!--home:demo-->

## Build with Portaqor

In the sample service desk, two customers open the same case. When one saves an edit, the
other sees it immediately. Only one of them has permission to delete the case.

[Try the two-user demo](guides/try.md#edit-an-account-case)

<!--/home-->

<!--home:tasks-->

- **[Dataverse permissions](guides/permissions.md)** Combine web roles and table permissions with your own C# rules.
- **[External APIs](guides/implicit-grant.md#call-an-external-service)** Call a service for the verified contact and keep its credentials on the server.
- **[Live updates](guides/live-updates.md#follow-a-case)** Follow edits over HTTP or [SignalR](guides/signalr.md) and [see who is viewing a record](guides/presence.md).
- **[Notifications](guides/live-updates.md#notify-contacts-and-web-roles)** Target contacts or web roles. Deliver to every tab or [one active tab across browsers](guides/live-updates.md#notify-one-active-tab).
- **[Background jobs](guides/jobs.md)** Run a [file import](guides/files.md) after the tab closes or schedule deadline reminders.

<!--/home-->

<!--/home-->

<!--home:monitor-->

<!--home:staff-->

## Monitor and troubleshoot

Use the [staff dashboard](guides/operations.md#read-the-dashboard) to spot connection failures,
slow queues and spikes in server errors.

When a user reports a failed request, enter their reference in **Find a reference** to see
related jobs, audit entries and logs.

[Trace a request](guides/operations.md#logs-and-the-reference-number) · [Follow a job](guides/operations.md#follow-a-job)

<!--/home-->

<!--home:preview-->

![Staff dashboard showing six server errors in 337 requests, one queued job and a paused webhook receiver.](images/landing-dashboard.webp)

[Open the full dashboard screenshot](images/overview-desktop.webp)

<!--/home-->

<!--/home-->

<!--home:more-->

[NuGet core](https://www.nuget.org/packages/Portaqor) · [NuGet Admin](https://www.nuget.org/packages/Portaqor.Admin) · [NuGet Testing](https://www.nuget.org/packages/Portaqor.Testing) · [NuGet Tool](https://www.nuget.org/packages/Portaqor.Tool) · [npm client](https://www.npmjs.com/package/portaqor) · [Install the packages](guides/installation.md#6-your-host)

[1.1.2 pull request and checks](https://github.com/maksii/portaqor/pull/6) · [Performance](performance.md)

[All guides](guides/README.md) · [Build your first service](guides/tutorial.md) · [JavaScript client](../src/client/README.md) · [.NET reference](contracts.md) · [Troubleshooting](guides/troubleshooting.md)

<!--/home-->

Portaqor is an independent project, not affiliated with or endorsed by Microsoft. Power Pages, Dataverse, Entra and Azure are
trademarks of the Microsoft group of companies.
