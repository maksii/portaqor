# Live updates

When one customer renames a case, other readers can see the new title without reloading.
The backend announces the change. Each page reads the row again with the current contact's permissions.

The client opens an HTTP stream by default and can fall back to polling. To use WebSockets, enable
[SignalR](signalr.md) on the host and select it when you create the client. Both transports use the
same scopes, callbacks and reconnect positions. Calls to read or change a record still use HTTP.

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
scope access and rechecks about every 30 seconds by default. For changes made outside your service, register a
[Dataverse webhook](integrations.md#dataverse-webhooks) or [catch up on missed changes](integrations.md#catch-up).

You can also [send messages and keep shared state](../contracts.md#live-updates), such as who is typing.
Treat that state as a hint. It gives no access rights and doesn't lock the row.

## Notify contacts and web roles

Register one message type for a site notice and another for a case page.

```csharp
p.Message<Deadline>("case.deadline");
p.Message<Editing>("case.editing", "case");

public sealed record Deadline(DateTimeOffset Due);
public sealed record Editing(int Editors);
```

Pass `context.Live` from an authorized handler and choose recipients from trusted application data. A message can target
up to 64 exact web role names, up to 256 contact IDs, or both. Include the audience in the 64 KB message budget.

```csharp
public static class CaseNotifications
{
    public static Task RemindAsync(ILive live, Guid ownerId, DateTimeOffset due, CancellationToken cancel)
    {
        var reviewers = new LiveAudience(roles: ["Case Manager", "Reviewer"], contacts: [ownerId]);
        return live.SendAsync(reviewers, new Deadline(due), cancel);
    }

    public static Task NotifyOwnerAsync(ILive live, Guid ownerId, Guid caseId, int editors, CancellationToken cancel)
    {
        var owner = new LiveAudience(contacts: [ownerId]);
        return live.SendAsync("case", caseId, owner, new Editing(editors), cancel);
    }
}
```

The deadline reaches each matching signed-in stream once, even if the owner holds both roles.
Each open tab has its own stream. The editing notice reaches only the owner's tabs following this case
with permission to see it. Omit `owner` in the second call to notify everyone following the case.
Use [presence](presence.md) to count distinct contacts on a form.

The server checks the sender's access to the case and the subscribers' access independently.
Visitors cannot send or receive audience messages. Even for a shared scope, a targeted message stays
on the sending sites. Role names are case-sensitive and must identify a single role on that site.
The browser receives an ordinary `onMessage` event without the contact list or web role names.

Live delivery uses the regular access rechecks. Reconnects and polling use the recipient's current
permissions, so someone who gains a role can receive a retained notice during replay. Keep sensitive
details behind a read operation. A retry or reconnect can repeat an event. Include a stable application
ID in the message when displaying it twice would matter.

Upgrade every instance, including workers and staff tools, before sending to audiences.
Older versions cannot deliver these events or handle the recipient list during contact export and erasure.

## Send and withdraw a named message

You can register several names with the same .NET type. Pass the name first to any send or broadcast method.
The page receives that name in `type`. A send without a name works only when the type has one registration.
An unknown name, mismatched type or ambiguous send raises `InvalidOperationException`.

```csharp
p.Message<CaseHint>("case.changed", "case");
p.Message<CaseHint>("case.opened", "case").KeptFor(TimeSpan.FromMinutes(1));

public sealed record CaseHint;

public static class CaseHints
{
    public static Task<Guid> OpenAsync(ILive live, Guid caseId, CancellationToken cancel) =>
        live.SendAsync("case.opened", "case", caseId, new CaseHint(), cancel);

    public static Task WithdrawAsync(ILive live, Guid messageId, CancellationToken cancel) =>
        live.WithdrawAsync(messageId, cancel);
}
```

Keep the ID from the named send if you may need to withdraw it. It is separate from the stream position
and the delivery ID of a notification. Only the original contact, system or schedule on the originating
site can withdraw the send. Visitors cannot withdraw messages. A missing ID or another sender's ID has
no effect. The withdrawal commits with the operation or job step and covers every destination site.
It stops replay and new notification claims. It cannot recall data already sent or in transit.

Call `KeptFor` immediately after the registration. Use at least one second and at most
`Retention:StreamEvents` for all tabs or `Retention:Notifications` for one active tab.
Expiry stops replay and claims even before cleanup. Other names and changes keep their usual lifetimes.
Upgrade all instances before relying on these limits. For personal text, send a hint and
[read the content separately](personal-data.md#what-portaqor-stores).

## Choose who can receive a message later

Use separate names when the same payload needs different privacy settings. Each option applies to
the preceding registration. Existing messages allow replay, and ordinary broadcasts include visitors
following their own job.

```csharp
p.Message<CaseHint>("case.typing", "case").WithoutReplay().KeptFor(TimeSpan.FromSeconds(10));
p.Message<CaseHint>("case.reminder", LiveDelivery.OneActiveTab, "case").NamedRecipientsOnly();
p.Broadcast<OfficeClosure>("office.members", includeVisitors: false);
```

- `WithoutReplay()` reaches open streams only. A page that polls, reconnects or waits for a new
  permission check can miss the message. An event already in transit can arrive on a newly opened
  stream. The database still holds the event for delivery between instances until normal cleanup.
  Use `KeptFor` to shorten that window. Queued notifications require retrieval, so
  `LiveDelivery.OneActiveTab` cannot use this option.
- `NamedRecipientsOnly()` accepts a direct contact, `SendToSelfAsync` or a `LiveAudience` with
  explicit contact IDs only. It rejects role lists, whole-scope sends and broadcasts. It works for
  both delivery modes. Each recipient must still pass the current access checks. Without this option,
  somebody who acquires a matching role later may claim a reminder while it is still available.
- `includeVisitors: false` reaches all active signed-in contacts on the site. To restrict delivery
  to staff with specific roles, send to a `LiveAudience` instead.

Deploy a tighter policy on every writer, reader and worker before relying on it. New readers apply
the current replay, recipient and visitor limits to retained messages. A later change that enables
replay or visitor access cannot widen a send stored as live-only or signed-in-only. Older versions
may miss these sends and do not enforce new restrictions on old data. Withdraw outstanding messages
or wait for expiry before rolling back or relaxing a restriction on older messages.

## Notify one active tab

Use the default `LiveDelivery.AllTabs` to keep every open view up to date. Use `LiveDelivery.OneActiveTab`
for a reminder that should appear in one focused tab per signed-in contact on a site, even when the
contact has several devices. Select the delivery mode when you register the message.

```csharp
p.Message<ReviewDue>("review.due", LiveDelivery.OneActiveTab, "case");
p.Message<InboxReminder>("inbox.reminder", LiveDelivery.OneActiveTab);
p.Broadcast<OfficeClosure>("office.closure", LiveDelivery.OneActiveTab);

public sealed record ReviewDue(DateTimeOffset Due);
public sealed record InboxReminder(int Unread);
public sealed record OfficeClosure(DateTimeOffset StartsAt);
```

Use the same send methods as above. For example, an authorized handler can call
`await context.Live.SendAsync("case", caseId, reviewers, new ReviewDue(due), cancel)`.
Omit `reviewers` to reach any authorized subscriber to that case. Use `SendToContactAsync` or an audience
for `InboxReminder` and `BroadcastAsync` for `OfficeClosure`. A broadcast in this mode reaches signed-in
contacts only. Visitors following a public job can still receive ordinary broadcasts.

Opt in to each type on the pages where the reminder makes sense. Use `notifications` with `follow`
or [`mount`](browser-integration.md). Here `showReminder` updates the page and returns a promise that
resolves when the update finishes.

```js
portaqor.follow({
  scopes: [{ name: 'case', key: caseId }],
  notifications: ['review.due', 'inbox.reminder', 'office.closure']
}, {
  async onMessage(message) {
    if (message.deliveryId) await showReminder(message.deliveryId, message.type, message.data);
  }
});
```

The contact must still qualify for the audience and have access to the case when the page claims
`review.due`. A role gained after the send can qualify while the notification is retained.
`inbox.reminder` and `office.closure` need no case scope. A `notifications` list also filters ordinary
`AllTabs` messages by type for this view. For example, use a separate subscription for `case.editing`
if the form also needs those messages. This lets two forms on one page listen for different types.
Each distinct matching handler in the client runs once for the delivery attempt.

- **While away.** A hidden, unfocused or offline page does not claim new notifications. On return,
  the client checks for pending notifications after the live connection is ready. It checks again
  on a `notice` hint and about every 30 seconds while eligible. The default window is 24 hours
  from the send, even if the event has expired from the stream. Set
  [`Retention:Notifications`](../contracts.md#database-limits-and-retention) to change it.
- **During delivery.** The server grants one 30-second lease per notification and contact on a site.
  The client renews it while handling the notification in a visible, focused tab and acknowledges it after all matching
  callbacks succeed. A rejected promise releases it for retry. The client remembers the last 256
  successful deliveries per handler in memory. That history does not survive reloading the page.
- **Slow handlers.** The client claims up to eight notifications per request and handles at most 32
  at once. It continues to renew and acknowledge existing work while waiting for capacity. Give
  external calls a timeout so an unresponsive service cannot occupy every slot. Independent jobs,
  live updates and calls can continue during that wait.
- **After an interruption.** A closed tab, lost acknowledgement or failed renewal can lead to another
  delivery. Use the site, contact and `deliveryId` together to recognize a retry across tabs and devices.
  For business actions, make the operation safe to repeat and give it a business key that also
  covers separate sends.
  Delivery cannot guarantee that an action happens exactly once or that a person read a reminder.

The [sample case board](../../samples/browser/case-board.js) combines both modes. A comment refreshes
every open board. **Request review** shows a banner on one active board per eligible contact.
The [backend](../../samples/Sample.Host/Integration/Notifications.cs) requires the sender to have
the **Notice Publisher** role and read access to that case.

[Upgrade the hosts and browser client](upgrade.md#check-compatibility) before enabling this mode.
For another client, see the [notification protocol](../contracts.md#claim-and-acknowledge-notifications).

## Share a value with selected viewers

To share a temporary note, let the page choose a [viewer reference](presence.md#show-who-does-what).
The handler resolves it to a `LiveAudience` for this key. An expired reference or a reference from another
key returns `conflict`. Use the same audience with `Live.SendAsync` to send a message.

```csharp
p.Scope("review").OnRecord("smp_order").Allow(Rule.Baseline())
    .TrackPresence(includeContactIds: true).Details<ReviewActivity>();
p.State<ReviewNote>("note", "review", TimeSpan.FromMinutes(10), durable: false).EndsWithPresence();

p.Operation<ShareNote, None>("review.share")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
    {
        var audience = await context.Live.Presence.AudienceAsync("review", input.OrderId, [input.Viewer], cancel);
        var entry = context.Originator.ContactId!.Value.ToString("D");
        await context.State.SetAsync("note", input.OrderId, entry, new ReviewNote(input.Text), audience, cancel);
        return None.Value;
    });

public sealed record ReviewActivity(string Part);
public sealed record ShareNote(Guid OrderId, Guid Viewer, string Text);
public sealed record ReviewNote(string Text);
```

- With `EndsWithPresence`, the author and every addressed contact must be present. The entry ends when
  any of them leaves the key on this site, or when the lifetime runs out. With no explicit lifetime the limit
  is one day. A reload has five seconds by default, configurable with `LeaveAfter`. A lost host stops counting
  open streams within 30 seconds. If the host already recorded a [longer return window](presence.md#return-after-navigation)
  for a closed conversation tab, that wait can last up to five minutes. Other tabs keep the visit alive. The handler still decides who may share what.
- Without `EndsWithPresence`, an audience can include both contacts and web roles. Both options require
  a scope without `SharedWith`. `GetAsync` returns unaddressed entries and those matching the caller.
  System and schedule calls can read all. Only matching subscribers receive change hints, including on replay.
  The author needs to be in the audience to see their own addressed entry. For a state read or update,
  the audience check uses the shorter of the handler's and the scope's decision ages. For server-only
  state the handler's age applies.
- `UpdateAsync` preserves the audience and checks it before calling your function. With `EndsWithPresence`,
  every contact who updates the value must be present. The entry ends when any writer or recipient leaves.
  A system update preserves those visits. `SetAsync` replaces the value, audience and visits.
  Omitting the audience makes the replacement visible to everyone allowed on the key.
  Choose entry names in the handler and authorize every replacement, removal and clear.
- With `durable: false`, a database failure can empty the state. Check [what backups retain](personal-data.md#shared-state-and-backups).
- For handlers that need no subscription, register `p.ServerState<ReviewNote>("draft", TimeSpan.FromMinutes(5), durable: false)`.
  This creates no scope and emits no events. Authorize the key and any use of the value in your handler.

### Choose state defaults

Suppose a reviewer shares a value with one other person, both should see it, and even an activity hint
could reveal sensitive timing. Give this registration its own policy.

```csharp
p.Scope("private-review").OnRecord("smp_order").Allow(Rule.Baseline());
p.State<PrivateNote>("private-note", "private-review", new StateOptions
{
    ExpiresAfter = TimeSpan.FromMinutes(10),
    Durable = false,
    RequireAudience = true,
    AllowRoleAudience = false,
    IncludeAuthor = true,
    AnnounceChanges = false,
    MaxValueBytes = 512,
});

public sealed record PrivateNote(string Text);
```

In a handler, pass `new StateWriteOptions(TimeSpan.FromMinutes(2), audience)` to `SetAsync` before
the cancellation token to shorten this write. A subsequent write starts a new lifetime. `UpdateAsync`
renews with the registered lifetime and keeps the original audience.

| Option | Default and effect |
| --- | --- |
| `ExpiresAfter` | One day. Choose one second to one day. A write can request one second up to this limit |
| `Durable` | True. False uses [unlogged storage](personal-data.md#shared-state-and-backups) |
| `EndsWithPresence` | False. True adds the visit checks described above |
| `RequireAudience` | False. True rejects an unaddressed set, claim, list addition or creation by update. A contact cannot read unaddressed entries |
| `AllowRoleAudience` | True unless `EndsWithPresence` or `SharedWith` applies. False excludes web roles from audiences |
| `IncludeAuthor` | False. True adds the writing contact to an explicit audience, within the same 256-contact limit |
| `AnnounceChanges` | True for scoped state. Always false for `ServerState`. False emits no hints for writes, removals or expiry |
| `ExportValueType` | False. True includes the value shape of an announced state in the [TypeScript contract](../contracts.md#types-for-typescript). It never adds values to change events |
| `MaxValueBytes` | 65,536. Lower it to bound one JSON value in UTF-8 bytes |
| `MaxKept` | 100. Lower it to restrict how many additions a handler may ask to keep. Named entries are separate |

Portaqor fills in omitted settings separately for each registration. Startup and contract generation reject conflicting choices.

- With `EndsWithPresence`, use contact IDs for an addressed entry. Leave `AllowRoleAudience` unset or set it to false.
- With `SharedWith`, the scope spans sites and cannot have a state audience. Leave `RequireAudience`, `IncludeAuthor`
  and `AllowRoleAudience` off or unset.
- With `RequireAudience`, omit `MaxKept`. List additions have no audience and are unavailable on this registration.
- For `ServerState`, omit `AnnounceChanges` and `ExportValueType` or set them to false.
  A scoped state with `AnnounceChanges = false` also cannot export a value type.

Use the same settings on every instance. Changing policy does not retract old hints or move stored entries.
For a change in confidentiality, start a new registration under a distinct name after upgrading all hosts.
Clear the old entries under the old registration. `ServerState<T>(name, options)` accepts the same limits,
always stays silent, and cannot use `EndsWithPresence`.

## Show the last changes

A form can show who changed something a moment ago. Add each change to a list in shared state. Portaqor keeps the
newest ones, also when several instances add at the same moment:

```csharp
p.State<OrderChange>("changes", "order", expiresAfter: TimeSpan.FromHours(1));

p.Operation<SetOrderStatus, None>("order.status")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Writes("smp_status")
    .Handle(async (context, input, cancel) =>
    {
        await context.Record.UpdateAsync(new { Smp_Status = input.Status }, cancel);
        var change = new OrderChange(context.Originator.ContactId, "status", DateTimeOffset.UtcNow);
        await context.State.AppendAsync("changes", input.OrderId, change, keep: 20, cancel);
        return None.Value;
    });

p.Operation<OrderKey, OrderChange[]>("order.changes")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .ReadOnly()
    .Handle(async (context, input, cancel) =>
    {
        var changes = await context.State.GetAsync<OrderChange>("changes", input.OrderId, cancel);
        // The names of the entries sort from the oldest addition to the newest.
        return [.. changes.OrderByDescending(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value)];
    });

public sealed record SetOrderStatus(Guid OrderId, int Status);
public sealed record OrderKey(Guid OrderId);
public sealed record OrderChange(Guid? Contact, string Field, DateTimeOffset At);
```

- Each addition sends a `state` event, and the page then calls `order.changes` again.
- The list belongs to the temporary state. An addition ends after `expiresAfter`, and erasing a contact removes what
  they added. For a history that must last, write rows.
- An entry that you set by name in the same state stays beside the list and does not count for `keep`.

To change one entry from its current value, such as a counter, use `UpdateAsync`. The function can run several times,
because it gets the newer value when somebody else was faster. So it must only calculate. The change takes
effect at once, also when the handler fails later. When the answer of PostgreSQL is lost, Portaqor does not count twice: the
page gets `outcome_unknown`, and a job runs its handler or step again.

```csharp
p.State<Votes>("votes", "order", expiresAfter: TimeSpan.FromHours(8));

p.Operation<Vote, Votes>("order.vote")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
        (await context.State.UpdateAsync<Votes>("votes", input.OrderId, "all", old => new((old?.Count ?? 0) + 1), cancel))!);

public sealed record Vote(Guid OrderId);
public sealed record Votes(int Count);
```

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

## Choose how often to check a scope

For busy pages that read presence or shared state, you can share a [positive record check](permissions.md#how-long-permissions-last)
with read-only operations on the same row. The following scope accepts a record check up to a minute old
and runs its rule every 45 seconds while a stream stays open.

```csharp
p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline())
    .MaxDecisionAge(TimeSpan.FromMinutes(1))
    .RecheckEvery(TimeSpan.FromSeconds(45))
    .TrackPresence(includeContactIds: true, announceChanges: true);
```

**Both settings affect revocation.** By default, a stream uses facts up to 30 seconds old and
holds events if the next check has not finished within 30 seconds. With the example above,
allow for up to 60 seconds of cached facts plus 45 seconds until the next check and two seconds
for it to finish. An outage holds events until the check succeeds. Other scopes on the same stream,
the contact and jobs still get their own checks. Opening a stream, polling and claiming a notification
always run the rule.

To reduce Dataverse reads on idle pages, a host that accepts older contact, role and site
information can raise both limits. For example, the following settings let live checks reuse
facts for up to 30 minutes. `Decisions:MaxAge` also changes the default for operations and jobs.
Keep shorter limits on sensitive registrations.

```json
{
  "Portaqor": {
    "Decisions": { "MaxAge": "00:30:00" },
    "Live": { "MaxDecisionAge": "00:30:00" }
  }
}
```

The contact check takes the shortest age of these two settings and all followed scopes,
including scopes whose next rule check is still some time away. The instance checks open
tabs of the same contact on a site together. A stricter tab or another caller using the same
facts can therefore cause earlier refreshes. Health checks can still call `WhoAmI`.

The server keeps checking access on its normal schedule. An expired token still ends the
stream. A contact or site clear, or a relevant table change reported to Portaqor, makes
the next stream check run the affected scope rule even before its own interval expires.
A dropped notification or a change outside Portaqor can still leave old access in effect
for the fact age plus the rule interval and two seconds. Set both limits to suit the
longest delay you can accept.

For an inbox with stricter access requirements, set `Live:MaxDecisionAge` to `00:00:00` and
`Live:RecheckEvery` to `00:00:05`. Streams then ask for fresh facts and check the contact, jobs
and scopes without a separate interval every five seconds. They hold delivery seven seconds
after the last check began if the new answer has not arrived. These shorter intervals cost
more Dataverse requests. The age limit also applies to polling and caps explicit scope ages.
A scope with its own `.RecheckEvery(...)` keeps its interval. Set `.MaxRecordAge(...)` to
limit reuse of the record check independently from roles and permissions.

## Limits

- Serve over HTTP/2, or several open tabs block further calls.
- A proxy must not buffer the stream. If it does, the page asks every 5 seconds.
- By default, each instance allows 10 streams per contact and 5,000 in total.
- Leave room for reconnects. If three instances each serve 5,000 streams and one stops, the other two are already full.
- A visitor can follow one job, with its key.
- After more than 10 minutes away or too many missed events, expect `reset`. Read the current state again.
  The new client also refreshes on [return from suspension](../../src/client/README.md#tabs-browsers-and-long-absences)
  when the server can still replay events.
- Budget for the periodic Dataverse access check per contact, even on an idle page. It counts against your [request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).

The settings are under [`Live`](../contracts.md#workers-live-updates-and-files).
