# Performance lab

Measure Portaqor on fixed containers and compare the result with an accepted run. You need Docker and the .NET SDK of `global.json`.

```bash
dotnet run -c Release --project tests/Portaqor.Performance -- list                 # scenarios and settings
dotnet run -c Release --project tests/Portaqor.Performance -- run smoke            # one scenario
dotnet run -c Release --project tests/Portaqor.Performance -- run all              # every scenario
dotnet run -c Release --project tests/Portaqor.Performance -- final                # the full runs and one report, about three hours
dotnet run -c Release --project tests/Portaqor.Performance -- accept artifacts/performance/<time>-smoke.json
dotnet run -c Release --project tests/Portaqor.Performance -- compare <result.json> [<other.json>]
```

`run` takes scenario settings as `name=value`, such as `rate=500 duration=10m instances=2`, and instance settings as `env.NAME=value`. Use
`pg.NAME=value` for PostgreSQL. Results and container logs are in `artifacts/performance`.

## Scenarios

| Scenario | What it loads |
| --- | --- |
| `smoke` | Calls with and without Dataverse |
| `calls`, `save` | Time that Portaqor adds to calls that read and save |
| `platform-save` | PostgreSQL commits alone, to compare with `save` |
| `throughput`, `scale` | The most calls of one, two and three instances |
| `flood`, `greedy`, `slowservice` | Signed-in calls beside public calls, one busy contact or a slow service |
| `overload`, `stress` | More load than the instance takes |
| `jobstart`, `jobstart-nolisten` | Delay until a job starts |
| `jobrate`, `jobstress` | Jobs at a fixed and a rising rate |
| `bulk`, `bulk-pages` | A bulk job, alone and beside page calls |
| `fairness` | A job of one portal behind 10,000 jobs of another |
| `streams`, `streams-5000`, `streams-15000`, `streams-contacts`, `streams-stress` | Live updates |
| `endurance` | 52 minutes of mixed load on three instances with failures, then up to 7 minutes to finish accepted work |

`final` takes `only=calls,save` to pick runs and `rehearsal=true` for short times.

### Throughput

The echo handler makes no Dataverse calls. Authorization reads active contacts and roles on cache misses.
With the default `window=same`, the first 60 seconds of the load warm the instance and connections.
`cold.failed` counts every response other than 200 and every call without a response during warm-up.
`cold.status.*` splits that count by status, with `0` for transport failures and `other` for unlisted statuses.
`cold.refused.without.pause` counts the subset of 429 and 503 responses missing `Retry-After`.

Compare `cold.started` and `measured.started` with `cold.expected` and `measured.expected`. The `dropped` target
counts a shortfall in the measured window after an allowance of two calls. Starts near the boundary can move
between windows. Across both windows compare `total.expected` and `total.started` with `k6.iterations`, `k6.http.requests`
and `k6.dropped.iterations`. The last counts scheduled iterations that k6 could not start. A missing k6
counter is omitted.

`dataverse.one.contact` and `dataverse.several.contacts` count batches reading contact facts across both windows.
`journal.503` counts 503s stored by the host across both windows. `journal.503.dataverse.queue.full` counts the
subset with the Dataverse queue limit message. The journal writes asynchronously and can lose entries under load.
These diagnostics do not change the pass criteria.

### Overload

For both `normal` and `over`, `errors` includes calls without an HTTP response (`closed`) and
unexpected HTTP responses (`errors.<status>` or `errors.other`). The `transport.*` counts break down
`closed` by [k6 error code](https://grafana.com/docs/k6/latest/javascript-api/error-codes/), with
`other` for unlisted or absent codes. A call can time out (1050), fail to connect (1210 to 1213)
or lose a connection to a reset (1220). If k6 reports `cannot assign requested address`, the call
counts once under `transport.eaddrnotavail` instead of its numeric code. The report stores no error text.
The separate `refused` count covers 429 and 503 responses.
`refused.without.pause` counts refusals missing `Retry-After`.

Compare `iterations`, `http.requests` and `not.sent` with the scheduled load. The report includes
peak active and maximum available callers, plus the [k6 timings](https://grafana.com/docs/k6/latest/using-k6/metrics/reference/)
for waiting for a connection, establishing it and waiting for the first response byte.

To compare the bare server at the same arrival rates, take `capacity` from a product run and supply
it as `productcapacity`. For example, if the half-core product run measured 5,056 calls/s, use

```bash
dotnet run -c Release --project tests/Portaqor.Performance -- run overload duration=2m warmup=60s mix=ping:1 cpus=0.5 delay=20 times=recorded target=bare productcapacity=5056
```

The control measures its own capacity and uses the supplied value for the normal and overload phases
(3,539 and 15,168 calls/s here). This optional setting is recorded for comparison and requires
`callers=0`. The standard `final` runs still derive both rates from each target's own capacity.

### Stream opening and recovery

`open.seconds` measures how long it takes to open all requested streams together. The lab allows the
planned ramp time plus three minutes. A timeout records `-1` and fails the run through `open.timeouts`,
even if the streams connect later. With `cycles=2` or more, each repeat has its own measurements,
starting with `cycle2.open.seconds` and `cycle2.open.timeouts`. The intentional load above the stream
limit in the stress test is separate.

The `streams-15000` scenario stops one instance while sending contact messages. In Docker, the lab
waits 30 seconds by default, starts the instance and then measures recovery. Azure restarts the instance
automatically, so some streams may already have reconnected by the time the lab finishes the same wait.
`lost.back` measures seconds from that point until all streams are open together. After four minutes it
records `-1` and the run fails through `lost.timeouts`.

Three counts cover the entire loss and recovery phase. They have no targets.
`lost.publishFailed` counts publication calls without a successful response. One call can address several
contacts. If the response was lost, the messages may still have reached them.
`lost.refused` counts 429 and 503 responses to stream requests. `lost.failures` counts stream errors, including
broken connections. A single stream can make several attempts.

`total.missing` includes this phase. It compares the expected deliveries from successful calls with
receipts counted once per stream and message ID. The normal latency target applies outside this phase.

Across all phases, `total.resets` retains its original meaning of position resets. `total.resets.delayed`
counts reset frames caused by delivery delays. `all.resets` sums both. Nonzero delay counts also appear
by phase, for example `recovery-news.resets.delayed`. The phase is when the client received the frame.

`all.refused`, `all.failures` and `all.publishFailed` include instance loss, excess streams and closure.
`all.unauthorized` counts HTTP 401 responses already included in stream failures. These diagnostics
leave the ordinary-load targets and comparisons unchanged.

### Stream stress

`streams-stress` returns to normal contact traffic after the last contact and fan-out steps.
`recovery-events.elapsed` and `recovery-news.elapsed` start when the runner stops the corresponding
stress load. They end at the first send in a ten-second slice whose p95 and every later slice's p95
are within the larger of 20% or 50 ms above the normal p95. The limit is 60 seconds. Missing recovery
observations fail through `unobserved`. The original `seconds` measurements still count slices
from the start of normal traffic and retain their targets.

By default the runner waits for outstanding deliveries before sending normal traffic. That wait counts
toward `elapsed`. Run `streams-stress immediate=true` to resume normal traffic while earlier messages
are still arriving. Compare runs with the same setting. Each stress step records `drain`, the seconds
from stopping that step to its last receipt, and `delivered`, receipts per second from its first send
to its last receipt. The raw windows in `streams.json` use Unix milliseconds for `stressStoppedAt`,
`firstSent` and `lastReceived`. Keep the runner, hosts and load generators on synchronized clocks.

### Site broadcasts

By default the fanout phase sends to the `news` scope. Set `env.Perf__Broadcast=true` to send the same messages with
`BroadcastAsync` and keep the delivery and delay checks. Use `follow=none` to run without any explicit subscriptions.

```bash
dotnet run -c Release --project tests/Portaqor.Performance -- run streams instances=2 follow=none env.Perf__Broadcast=true
```

## Pass or fail

`run` checks the scenario's targets even before you accept a result. Once `accept` creates
`tests/Portaqor.Performance/accepted/<scenario>.json`, local runs also fail if a comparable value is missing or
more than 20% worse than in that file (`margin=0.2`).

| Exit code | Meaning |
| --- | --- |
| 0 | Passed |
| 1 | A value is worse, or a target is missed |
| 2 | It could not run, or `accept` refused |
| 3 | The accepted run is from another machine or settings |

Accept results only from a fixed, quiet machine. `accept` refuses a run disturbed by other programs, one of uncommitted code and one with `slow=`.

For local runs with named phases, check `loadByPhase` in the JSON or the phase table in the final report. The `load` summary uses the phase
with the highest mean outside CPU use and flags disturbance in any phase. With `overload target=bare`, use `over.bare.cpu` and
`over.bare.memory.max` for the server under load. The `over.host.*` values still describe the idle Portaqor instance.

## The same lab on Azure

See [azure](azure/README.md).

## A new scenario

Add it to `Scenarios.cs` with a name, settings and a method that loads inside `containers.MeasureAsync` and adds values with `report.Add`.
`Lab/Containers.cs` has the helpers. New operations and jobs go to `Roles/HostRole.cs`.
