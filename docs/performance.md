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

## Size your deployment

Run the [performance lab](../tests/Portaqor.Performance/README.md) with a workload close to yours.
Check [queue depth and stream capacity](guides/operations.md#under-load) before adding instances.
Requests that read or write Dataverse still share
[Dataverse's request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).
The published measurements used an Azure trial subscription.
