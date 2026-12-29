# SignalR

Use SignalR when a page should receive [live updates](live-updates.md) over a WebSocket.
Enable the hub on the API host, then choose SignalR on each client that needs it. Other clients
on the same host continue to use the HTTP stream with polling fallback. Calls, uploads, reads
and job submissions still use HTTP.

[Compare HTTP streaming and SignalR](../performance.md#http-streaming-or-signalr) for measured setup and delivery times, fallback behavior and hosting costs.

## Choose where the hub runs

| Option | What you run | When to use it |
| --- | --- | --- |
| Self-hosted | The ASP.NET Core hub in each Portaqor API instance | Local tests, offline Docker and deployments where you manage the WebSockets |
| Azure SignalR Service | The same application hub, a relay in each API instance and a service in Default mode | Deployments that need Azure to route connections to hub servers |

Both options use the existing Portaqor database, workers, portal settings and access rules.
The page connects only to the API. A relay keeps one inbound and one outbound WebSocket per
connected page. Budget for both sockets, the additional network hop and the Azure charges.
The service does not remove the open connections from your API instances.

## Self-hosted

Start with [your host](installation.md#6-your-host). Keep `builder.AddPortaqor(...)` and
`app.MapPortaqor()`. Call `builder.Services.AddPortaqorSignalR();` before `builder.Build()` in the API process.

The server uses the ASP.NET Core shared framework. This option needs no cloud account, service
connection string or additional server package. In a [local test](testing.md), pass the same
registration to the test host.

```csharp
var options = new Portaqor.Testing.PortaqorTestOptions
{
    Services = services => services.AddPortaqorSignalR()
};
```

## Azure SignalR Service

1. Create an Azure SignalR Service in [Default mode](https://learn.microsoft.com/en-us/azure/azure-signalr/concept-service-mode).
   Allow your exact portal origins and outbound HTTPS and WebSockets from the API hosts to the service on port 443.
2. Add the Azure SDK to the **host project**. These versions work with the .NET 11 host.
   Keep a newer patched version of `Microsoft.Bcl.Cryptography` if the host already uses one.

   ```bash
   dotnet add package Microsoft.Bcl.Cryptography --version 10.0.16
   dotnet add package Microsoft.Azure.SignalR --version 1.34.2
   ```

3. Choose a single trusted service origin. In place of the self-hosted registration, use the
   Azure SDK on each API instance. Its SignalR configuration also affects other hubs in that application.

   <!-- example: none -->
   ```csharp
   using Microsoft.Extensions.DependencyInjection;
   using Portaqor;

   // Before builder.Build()
   builder.Services.AddPortaqorSignalR(new Uri("https://example.service.signalr.net"))
       .AddAzureSignalR();
   ```

4. Give the host's [managed identity](https://learn.microsoft.com/en-us/azure/azure-signalr/signalr-howto-authorize-managed-identity)
   the `SignalR App Server` role on that service. Set `Azure:SignalR:ConnectionString` on the host.
   For a system-assigned identity, the environment variable looks like this.

   ```text
   Azure__SignalR__ConnectionString=Endpoint=https://example.service.signalr.net;AuthType=azure.msi;Version=1.0;
   ```

   Use the same endpoint as in the registration. For a local trial against Azure, supply the
   [service connection string](https://learn.microsoft.com/en-us/azure/azure-signalr/concept-connection-string)
   from a host secret store. Keep it out of the page, source control and logs.

The relay runs [negotiation](https://learn.microsoft.com/en-us/azure/azure-signalr/signalr-concept-client-negotiation)
inside the host. It checks the SDK's destination against the configured HTTPS origin and opens a
secure WebSocket with the Azure credential in the `Authorization` header. It refuses redirects
and unexpected addresses or query parameters. The browser receives no Azure credential or
connection token. The relay forwards the portal origin. Visitors can share the relay's address
for IP-based limits. Apply connection limits at your public proxy as well.

## Allow the WebSocket

At your [proxy](installation.md#8-proxy-and-tls), support the WebSocket upgrade on `/v1/signalr`.
Preserve `Origin` and, for HTTP/1.1, forward `Upgrade` and `Connection`. Keep idle timeouts above
the heartbeat interval. Continue to allow the existing HTTP endpoints. In the portal's Content
Security Policy, include both the HTTPS and WSS addresses in `connect-src`, for example
`connect-src 'self' https://api.example.com wss://api.example.com`. Use TLS outside local loopback tests.

## Select SignalR on the page

Use the [matching client](browser-integration.md#get-the-matching-client) and add Microsoft's
JavaScript SDK to the page bundle. The SDK is optional and ships separately.

```bash
npm install @microsoft/signalr@11.0.0
```

For the [case example](live-updates.md#follow-a-case), `caseId` identifies the case and `read`
calls your read operation to render it. This code works with either server option.

```js
import * as hub from '@microsoft/signalr';
import { createClient } from 'portaqor';
import { signalR } from 'portaqor/browser';

const client = createClient({
  url: 'https://api.example.com',
  site: 'customers',
  clientId: 'portaqor',
  liveTransport: signalR(hub),
});

client.follow(
  { scopes: [{ name: 'case', key: caseId }] },
  { onReady: read, onChanged: read, onReset: read },
);
```

For the smaller client, import `createClient` from `portaqor/core`. With classic scripts, load
Microsoft's browser SDK and the [Portaqor browser helper](../../src/client/README.md#signalr),
then use `liveTransport: PortaqorBrowser.signalR(signalR)`.

## Access and delivery

- Only supply trusted code to `liveTransport`. The adapter sends the portal identity or visitor
  job key inside the `Follow` invocation over the secure socket. Keep WebSocket payload capture,
  request body logging and detailed SignalR tracing off.
- A successful upgrade checks the browser origin. Each `Follow` checks the site and identity
  again through the same endpoint as an HTTP stream. The same contact, web role, table permission,
  subscription, audience, expiry and periodic access checks apply. A visitor can follow one job
  with its key. A refused topic triggers `onRefused` and other allowed topics continue.
- The client reconnects using the last delivered position. It retries SignalR without switching
  to polling. A reconnect can repeat an event. Read current data on `onReady` and `onReset`.
  After more than ten minutes away by default or too many missed changes, replay can be incomplete.
  Messages registered without replay are lost during an outage.
- The [live limits](live-updates.md#limits) still apply. The adapter reconnects if the page falls
  behind and fills its 1 MiB queue. Leave capacity for reconnects on both the host and the service.

## Verify and roll back

1. Open a permitted page. Check for a WebSocket to `/v1/signalr` with no query, `onMode('live')`
   and `onReady`. Make a change from another tab and confirm the reader refreshes.
2. Try the same case as a contact without access, then remove a permitted contact's role or
   parent record access. Check the refusal after the configured access recheck. Confirm the
   [read operation](live-updates.md#follow-a-case) enforces its own permissions.
3. Disconnect briefly and change the case while offline. Expect `connecting` followed by `live`
   and a refreshed view. Track `onEnd` for terminal errors.
4. If an upgrade fails, check the proxy and portal policy. The host rejects query strings and
   public negotiation with HTTP 400 and an unlisted origin with 403. A 503 from the relay can
   indicate an unavailable service, failed negotiation or a mismatched endpoint. Check the Azure
   server connections, configuration and identity permissions.
5. To revert, omit `liveTransport` on the page or set it to `'auto'`. Keep the hub enabled until
   cached clients have switched back. Then remove the registration and any unused Azure resources.
