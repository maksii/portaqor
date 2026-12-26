# Performance

What you can expect at least from one instance with 2 CPU cores and 4 GB of memory, with a PostgreSQL server of 2 cores.

| What | You can expect |
| --- | --- |
| Calls that need no Dataverse | 2,000 a second |
| Time that Portaqor adds to a call that reads | 1 ms or less, for 95 of 100 calls |
| Time that Portaqor adds to a call that saves | 20 ms or less, for 95 of 100 calls |
| Open pages with live updates | 5,000 |
| Delay of a live update | 0.5 s or less, for 95 of 100 updates |
| Small jobs | 100 a second |
| Open pages with three instances | 15,000 |

Measured on an Azure trial subscription with a simulated Dataverse. A production environment can be faster. The time that
Dataverse itself needs comes on top.

To carry more, add instances; calls that read or write Dataverse stay within
[Dataverse's request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).
