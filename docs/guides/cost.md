# Cost

Portaqor has no license fee under the [MIT license](../../LICENSE). To estimate the cost of running it,
start with a representative week of traffic. Measure peak usage as well as totals.

| Cost | Depends on |
| --- | --- |
| Power Pages capacity | Signed-in contacts and anonymous visitors |
| Dataverse | Storage and [request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits) |
| Instances | CPU, memory, number of instances and hours running |
| PostgreSQL | Size, storage, backups, high availability |
| Logs and traces | Volume and retention |
| [SignalR](signalr.md), if enabled | Open sockets on the host and, for Azure SignalR Service, the tier, units and message volume |
| Network | Data sent to portals and other systems |

Include idle hours, backup retention and the extra [instances](operations.md#instances) needed to handle
a failure. For Azure, use the [deployment estimate](../../deploy/azure/README.md#estimate-the-cost) to
find the corresponding inputs in the pricing calculator.
