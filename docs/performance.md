# Performance

These figures summarize separate [Azure benchmark runs](../tests/Portaqor.Performance/azure/accepted) with
simulated Dataverse. Each Portaqor instance had 2 CPU cores and 4 GB of memory. PostgreSQL had 2 cores.
Each test used one instance unless stated otherwise.

Use the numbers as a starting point for sizing. The tests measured each workload separately. They do
not show how many calls, jobs and streams the same instance can handle at once.

| What | Benchmark result |
| --- | --- |
| Calls that need no Dataverse | 2,000 per second |
| Time that Portaqor adds to a call that reads | 1 ms or less, for 95 of 100 calls |
| Time that Portaqor adds to a call that saves | 20 ms or less, for 95 of 100 calls |
| Open pages with live updates | 5,000 |
| Delay of a live update | 0.5 s or less, for 95 of 100 updates |
| Small jobs | About 100 per second |
| Open pages with three instances | 15,000 |

## Reading the numbers

The 95th percentile (p95) describes the time within which 95% of requests finished. The read and save
figures measure the time Portaqor added. Include Dataverse time when estimating the delay a user sees.

For example, the [save test](../tests/Portaqor.Performance/azure/accepted/save.json) targeted 200 saves
per second for 10 minutes. Added time was 14.66 ms at p95, and total time was 64.47 ms at p95. The run
recorded zero failed calls but dropped 17 of the 120,000 planned calls, missing its zero-drop target.

## Short checks for 1.1.2

See [the 1.1.2 pull request](https://github.com/maksii/portaqor/pull/6) for the changes and current check results.
These tests used one signed-in browser at a time. They measure two different parts of a request.
Both tables use nearest-rank percentiles. For 30 calls ordered by duration, p50 is the 15th and
p95 is the 29th. Use the figures to plan your own test. They do not establish a capacity limit.

### Reading an order list from Power Pages

A signed-in contact called a .NET host on Azure Container Apps from two private Power Pages sites.
The handler queried online Dataverse for orders through a custom membership table. One order
belonged to the contact's branch and one belonged to a different branch. The operation returned
only the first order on all 60 calls.

| Authorization | Calls | p50 | p95 | Maximum |
| --- | ---: | ---: | ---: | ---: |
| Standard | 30 | 343 ms | 381 ms | 409 ms |
| Enhanced | 30 | 354 ms | 500 ms | 549 ms |

Each series ran sequentially after sign-in and initial reads. The browser timed the complete call,
including network and Dataverse time. Both sites used the enhanced **data model**. The second also
required Power Pages [record filters](guides/permissions.md#the-permission-model). Timing varied
between requests. A sample this small cannot isolate the cost of those filters.

## HTTP streaming or SignalR

Keep the built-in HTTP stream when you need automatic polling fallback. In this short test,
self-hosted SignalR delivered changes at about the same speed. Azure SignalR Service added a
network hop. Choose the transport for the connections you can support and how you want to route
them, then measure it from a typical user location.

### Time to receive a change

One Chromium tab followed a record and timed each operation from the call to its change callback.
The .NET 11 host and PostgreSQL 18 ran locally with a simulated portal and Dataverse. The Azure
test used a live Azure SignalR Service instance in Default mode through the [host relay](guides/signalr.md).

| Live transport | First connection | p50 change | p95 change | Maximum change |
| --- | ---: | ---: | ---: | ---: |
| HTTP stream (default) | 127 ms | 30.9 ms | 32.1 ms | 32.3 ms |
| Self-hosted SignalR | 120 ms | 30.8 ms | 32.7 ms | 33.5 ms |
| Azure SignalR Service | 480 ms | 46.1 ms | 47.9 ms | 48.1 ms |

Compared with HTTP streaming, the p95 delay for self-hosted SignalR was **0.6 ms higher (1.9%)**.
Its p50 was 0.1 ms lower. The sample is too small to establish a consistent advantage for either
local transport. With Azure SignalR Service, p95 was **15.8 ms higher (49.2%)** and the first
connection took 353 ms longer. A page that opens a connection for a single update pays that setup
cost more often than a dashboard that stays connected.

The first connection is one observation from subscription to readiness. Each latency series excludes
three warm-up changes and includes the next 30. All three transports delivered all 33 changes and
refused the unassigned scope. In separate disconnect tests both SignalR paths replayed the missed
change without a reset. Other checks ran on the same computer. A previous Azure run reached 87 ms
at p95, so measure again from the regions your users and host will use.

### Choosing a transport

| Transport | Benefit | What to plan for |
| --- | --- | --- |
| Built-in HTTP stream | No extra browser SDK. The default client can switch to polling if streaming fails. | Disable response buffering in the proxy. Polling can add requests and delay updates. |
| Self-hosted SignalR | Use the ASP.NET Core hub locally, in Docker or on your own servers without a cloud service. | Install the browser SDK and allow WebSocket upgrades. The client retries SignalR without switching to polling. |
| Azure SignalR Service | Azure routes connections to hub servers. The API relay keeps the service credential off the page. | The browser still needs WebSockets. Budget for Azure charges and two sockets on the API host per connected page, one inbound and one outbound. |

All three use the same access checks and replay rules. Ordinary calls still use HTTP. The
capacity measurements at the top of this page apply to the built-in stream.
We did not measure SignalR capacity at those connection counts. See [SignalR setup](guides/signalr.md)
and [live update limits](guides/live-updates.md#limits) before choosing a deployment.

## Size your deployment

Run the [performance lab](../tests/Portaqor.Performance/README.md) with a workload close to yours.
Check [queue depth and stream capacity](guides/operations.md#under-load) before adding instances.
Requests that read or write Dataverse still share
[Dataverse's request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).
The published measurements used an Azure trial subscription.
