# Live updates

When one customer renames a case, other readers can see the new title without reloading.
The backend announces the change. Each page reads the row again with the current contact's permissions.

## Follow a case

Register a scope to decide who may follow a case. Call `ChangedAsync` after the update succeeds.

```csharp
p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());

p.Operation<Rename, None>("case.rename")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Writes("smp_title")
    .Handle(async (context, input, cancel) =>
    {
        await context.Record.UpdateAsync(new { Smp_Title = input.Title }, cancel);
        await context.Live.ChangedAsync("case", input.CaseId, cancel);
        return None.Value;
    });

public sealed record Rename(Guid CaseId, [StringLength(200)] string Title);
```

In the [browser client](../../src/client/README.md#live-updates), use the same scope name and case ID.
Here `read` calls your read operation and renders the current title.

```js
portaqor.follow({ scopes: [{ name: 'case', key: caseId }] }, { onReady: read, onChanged: read, onReset: read });
```

- `onReady` reads the row once the stream is open, catching a change made while the page loaded.
- `onChanged` gets a scope and key. The event omits the row data.
- `onReset` reads again when events may be missing. A delayed stream may still deliver older messages.

One stream per tab carries row changes, messages and [job progress](jobs.md). Portaqor checks each subscriber's
scope access and rechecks about every 30 seconds. For changes made outside your service, register a
[Dataverse webhook](integrations.md#dataverse-webhooks) or [catch up on missed changes](integrations.md#catch-up).

You can also [send messages and keep shared state](../contracts.md#live-updates), such as who is typing.
Treat that state as a hint. It gives no access rights and doesn't lock the row.

## Page visits and maintenance notices

[Try these notices in two windows](try.md#notify-other-pages). The
[sample backend](../../samples/Sample.Host/Integration/Notifications.cs) uses a fixed key for Orders.
For each case it uses the case ID and checks read access.

**Page visits.** In one transaction, `SendToSelfAsync` sends a private marker to the opening
contact and `SendToOthersAsync` sends an empty notice to other readers. Both messages use the same scope and key, so
they stay in order even while a permission check holds back delivery. The tab ignores notices before its marker.
If a reset arrives first, the tab can ask once for a replacement with `case.opened.marker` or `orders.opened.marker`.
Neither operation announces another visit. If no marker arrives within 10 seconds of sending the opening request,
the page asks you to save your work and reopen the case or reload Orders. A late marker clears the warning and
enables notices for subsequent visits.
The notice reports a visit and skips all tabs of the sender. It can't tell you who is still there.

**Maintenance.** Only the **Notice Publisher** web role can call `maintenance.announce`. Use `BroadcastAsync` for public information only.
It reaches connected pages on the caller's site, including visitors following a report with its key. The [shared script](../../samples/environment/pages/sample.js)
uses `follow({ messages: true }, …)` for signed-in visitors even when they have no rows or jobs.
The [public page](../../samples/environment/pages/sample-status.js) listens for progress and notices on the same subscription
only during the report. **Notice sent** confirms publication. A reconnect can replay a missed notice,
but the sample hides it if maintenance has already started.

**Upgrading from 1.0.0.** [Upgrade every API instance](upgrade.md#check-compatibility) before enabling visits and
maintenance notices. The 1.0.0 server has no handlers for them. The 1.0.0 browser client can still receive messages
from the upgraded server when following a scope or job. The sample uses the signed-in `page` scope with key `notices`
or reuses a visible case scope to stay within the topic limit. For public reports it uses `follow({ jobs: [job] }, …)`
with `onJob` and `onMessage`. Message-only subscriptions and the `onMessage` option on `job.finished` require client 1.1.

The [header](../../samples/environment/pages/header.html) gets the current UTC time from Liquid on each page load.
The script adds elapsed time since navigation, so changing the device clock won't hide a warning or revive an expired one.
Keep the portal and backend clocks in sync and serve the header fresh. The sample rounds the timestamp up to the next second
and counts page load time, so a notice can disappear slightly early.

Run the [browser tests](../../tests/browser/notifications.spec.mjs) from the repository root with Docker Compose,
Node.js 24 or later and the .NET 11 SDK. Compose pulls the simulator image.

```bash
npm ci --prefix src/client
node tests/browser/run.mjs notifications.spec.mjs
```

## Limits

- Serve over HTTP/2, or several open tabs block further calls.
- A proxy must not buffer the stream. If it does, the page asks every 5 seconds.
- By default, each instance allows 10 streams per contact and 5,000 in total.
- Leave room for reconnects. If three instances each serve 5,000 streams and one stops, the other two are already full.
- A visitor can follow one job, with its key.
- After more than 10 minutes away or too many missed events, expect `reset`. Read the current state again.
- Budget for the periodic Dataverse access check per contact, even on an idle page. It counts against your [request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).

The settings are under [`Live`](../contracts.md#workers-live-updates-and-files).
