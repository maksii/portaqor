# Who has a form open?

To show how many people have a case form open, give the form its own scope. A search result
can follow the case for changes without counting as an open editor. Presence is off by default.

## Count distinct contacts

Register the scope and a read operation. Both require access to the case.

```csharp
p.Scope("case-form").OnRecord("smp_case").Allow(Rule.Baseline()).TrackPresence();

p.Operation<CaseKey, ViewerCount>("case.viewers")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Baseline()).ReadOnly()
    .Handle(async (context, input, cancel) =>
        new ViewerCount(await context.Live.Presence.CountAsync("case-form", input.CaseId, cancel)));

public sealed record CaseKey(Guid CaseId);
public sealed record ViewerCount(int Count);
```

With the [browser client](browser-integration.md), follow the scope while the form is open.
Close the subscription when leaving the form.

```js
const viewers = document.getElementById('viewers');
const form = client.mount({ scopes: [{ name: 'case-form', key: caseId }] }, {
  read: signal => client.run('case.viewers', { caseId }, { signal }),
  onData({ count }) { viewers.textContent = String(count); },
  onError() { viewers.textContent = ''; }
});

dialog.addEventListener('close', () => form.close(), { once: true });
```

Ten signed-in contacts following the same form count as ten, even if each has several tabs
connected to different instances. This includes the caller if they are following.

## Keep the count current

By default, joining and leaving do not send a notification. To tell the pages, register the scope with
`announceChanges`. The browser client needs version 1.1.2. During a [rolling upgrade](upgrade.md#check-compatibility) the updated
hosts also tell who comes and goes on the older ones.

```csharp
p.Scope("case-editors").OnRecord("smp_case").Allow(Rule.Baseline()).TrackPresence(announceChanges: true);
```

Add an operation `case.editors` that counts this scope, as `case.viewers` does above. The mounted view rereads
the count automatically. The event holds only the scope and key, so your operation still decides who sees a number or a name.

```js
const editors = client.mount({ scopes: [{ name: 'case-editors', key: caseId }] }, {
  read: signal => client.run('case.editors', { caseId }, { signal }),
  onData({ count }) { viewers.textContent = String(count); }
});
```

- Pages get one event when a contact opens the first tab and one when the last tab is gone. More tabs, renewed
  checks and the [planned end of a stream](../contracts.md#live-stream) send nothing.
- A closed tab is announced within about two seconds. Until then the contact still counts, so a page that reloads
  or reconnects within a second does not leave and come back. After a lost connection, a page that handles `onPresence`
  returns in this time if the host answers. A slower return is announced as a departure and an arrival.
- A page that [polls](#when-counts-change) leaves within 20 seconds, or within 90 if it was in the background, where it polls less often.
- A tab in the background still counts, because its form is open. Its connection stays until nobody has used the
  page for 30 minutes and its token ends, or until the browser freezes or discards the tab.
- A contact who loses access to one scope leaves that scope and stays in the others on the page.
- If a host crashes, its contacts are announced within 35 seconds. When a host stops normally, its
  contacts have about 8 seconds to reach another one before they count as gone.
- When many people come and go together, one event can stand for several of them.
- A page can hear of its own arrival. In a scope shared across sites, only the site whose count changed is told.

Without the option, you can still show a fresh count after an edit. Read the count in the save handler and
[send a message](live-updates.md) to that scope and key, as the
[sample case module](../../samples/Sample.Host/Cases/CaseModule.cs) does.

## Show who does what

To show who has an order open, since when and on which part of the form, declare details for the scope. They
need `includeContactIds: true`. Changes are announced by default. The browser client needs version 1.1.2.

```csharp
p.Scope("order-form").OnRecord("smp_order").Allow(Rule.Baseline())
    .TrackPresence(includeContactIds: true).Details<FormActivity>();

p.Operation<OrderKey, OrderVisitors>("order.visitors")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline()).ReadOnly()
    .Handle(async (context, input, cancel) =>
    {
        var there = await context.Live.Presence.ViewersAsync<FormActivity>("order-form", input.OrderId, new(), cancel);
        return new OrderVisitors([.. there.Items.Select(viewer => new OrderVisitor(viewer.Since, viewer.Details?.Part, viewer.Details?.IsTyping ?? false))]);
    });

public sealed record FormActivity([property: RegularExpression("[a-z]{1,30}")] string Part, bool IsTyping = false);
public sealed record OrderKey(Guid OrderId);
public sealed record OrderVisitor(DateTimeOffset Since, string? Part, bool IsTyping);
public sealed record OrderVisitors(IReadOnlyList<OrderVisitor> Items);
```

Each `PresentContact` has a `ContactId`, `Since`, `Details` and a random `Ref`. Share just the reference with the page
to let it [choose a recipient](live-updates.md#share-a-value-with-selected-viewers). All tabs and hosts use the same
reference for that contact, site, key and visit. A new visit gets a fresh reference. If your page shows
[names](../contracts.md#names-of-contacts), decide in the operation what this caller may see.

In the page, call `setPresence` when something changes. No timer is needed.

```js
const visitors = client.mount({ scopes: [{ name: 'order-form', key: orderId }] }, {
  read: signal => client.run('order.visitors', { orderId }, { signal }),
  onData: ({ items }) => showVisitors(items)
});

form.addEventListener('focusin', event => visitors.setPresence({ part: event.target.name }));
```

- The server checks details like [an input](../contracts.md#input-and-result): unknown and missing fields and broken validation attributes are refused.
  They have at most 1 KB. A refused value is reported in the browser console, and the previous one stays.
- Only a contact who follows the scope, and whom its rule still allows, can set them, and only for themselves. Portaqor asks the rule each time.
- They belong to the open page. They end when it closes or loses access, and within 30 seconds after its host has crashed. A page that
  reconnects sends them again by itself.
- With several tabs, the tab that has set its details last counts. When it closes, the details of the other tab show again.
- `setPresence(null)` takes them back. Quick changes are combined: after the first ten, a page sends the newest value every three seconds.
- `Since` stays the same over a reload, another tab and a move to another host. It begins again after the contact has left.
- By default pages hear `onPresence` when visible details change. The event holds only the scope and key.
  Use `.Details<FormActivity>(announceChanges: false, maxBytes: 256)` to silence these hints and limit the JSON to 256 UTF-8 bytes.
  With silent details, `TrackPresence(announceChanges: true)` still notifies pages of arrivals and departures.
  Details remain available to authorized handlers. Omit `Details` to collect none.
- A contact counts for 5 seconds after the last page was closed, so that a change of page is no departure and arrival. Set another time from 1 to 30
  seconds with `.LeaveAfter(TimeSpan.FromSeconds(10))`. Set `.LeaveAfter(TimeSpan.Zero)` for immediate departure on a normal close.
  A reload can then end shared data and start a new visit. Planned stream renewals and host restarts keep their reconnect windows.
  The setting also applies to announcing scopes (default 1.2 seconds), conversations and state tied to presence (both default 5 seconds).
  A [conversation scope](#return-after-navigation) can wait longer for a return.
- Details are for people. Never decide access or a save by them, and leave out what the readers of the scope must not know.

### Show a verified role label

A page can put any text in a detail field. For a trusted label, choose the web roles the handler
may read on this scope. For example, add `.ViewerRoles("Order Manager", "Contributor")` after
`.Details<FormActivity>()` above. In the operation, first decide whether this caller may
see labels. Map `viewer.Roles.Contains("Order Manager")` to a label and leave it blank if none
of the chosen roles apply. Use [contact cards](#show-who-is-there) to add names. The page still
sends only its section and editing status. No heartbeat operation or shared state is needed.

- The default is an empty `Roles` list. Select 1 to 64 exact, case-sensitive names. The server
  checks active contacts on the current site, including roles for all signed-in contacts.
  Inactive, anonymous-only and ambiguous roles are excluded.
- The server reads missing contacts together for the page. Roles use the shorter of the operation
  and scope decision ages. Use `.ViewerRoles(TimeSpan.Zero, "Order Manager")` to ask Dataverse
  every time, or set a shorter positive age up to an hour. A role change alone sends no presence hint.
- The server keeps roles out of the presence lease, change events and JSON of `PresentContact`.
  Return only the label readers should see. Never use a viewer label to authorize an operation.

## Find active pages and viewers

Use `context.Live.Presence.ActiveAsync("case-form", new PageRequest(Size: 25), cancel)`
in a handler to get active keys and their `ContactCount`. Every returned key must pass the
scope rule for a contact. The operation must also authorize discovery. Consider limiting it to
staff because even the number of pages scanned can indicate activity. Visitors cannot query
presence. Trusted system and schedule calls can see active keys on their primary site. Even a
scope shared across sites keeps presence separate by site and environment.

To list contact IDs, explicitly choose `.TrackPresence(includeContactIds: true)` on the scope.
Then `context.Live.Presence.ViewersAsync("case-form", caseId, new PageRequest(Size: 25), cancel)`
returns a page of distinct contact IDs. Keep this data server-side unless the operation explicitly
permits its disclosure. Prefer counts when the user only needs to know that somebody else is editing.

Both methods accept pages of 1 to 100. Read `Items` and pass `NextToken` with the same page size
until the token is null. A page may be empty when none of its keys passed the check. Tokens are
protected and bound to the caller, operation, site and query. People can enter and leave between pages.

## Show who is there

To show names, register the columns of the contact that people may see. `Contacts.DescribeAsync` reads all viewers with one
request and keeps the names [in memory for a short time](../contracts.md#names-of-contacts).

```csharp
p.ContactCards("fullname");
p.Scope("case-desk").OnRecord("smp_case").Allow(Rule.Roles("Case Worker")).TrackPresence(includeContactIds: true);

p.Operation<DeskKey, DeskViewers>("case.desk.viewers")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.All(Rule.Roles("Case Worker"), Rule.Baseline())).ReadOnly()
    .Handle(async (context, input, cancel) =>
    {
        var viewers = await context.Live.Presence.ViewersAsync("case-desk", input.CaseId, new PageRequest(Size: 25), cancel);
        var contacts = await context.Contacts.DescribeAsync(viewers.Items, cancel);
        return new DeskViewers([.. contacts.Values.Select(contact => contact.Get<string>("fullname") ?? "").Order()]);
    });

public sealed record DeskKey(Guid CaseId);
public sealed record DeskViewers(string[] Names);
```

`DescribeAsync` checks no permission. Here the web role decides who sees names, so visitors and other contacts get none.

For a directory that needs current names of active contacts, register only the fields you need and disable the cache.
Use this registration in place of the earlier `ContactCards` call.

```csharp
p.ContactCards(new ContactCardOptions { Cache = false, MaxContacts = 50, BatchSize = 25 }, "fullname");
```

- By default Dataverse returns active contacts only. Set `IncludeInactive = true` if a handler needs
  historical names and may disclose them. Inactive contacts have no verified viewer roles with either setting.
  When cards are cached, a status change made outside Portaqor can take up to `MaxAge` to appear.
  Call `Access.ClearContactAsync` from a webhook to invalidate a card sooner.
- `Cache` defaults to true. False asks Dataverse on every call and retains no positive or negative answer between calls.
  `MaxAge` defaults to five minutes, configurable from one second to one hour.
- `Capacity` limits cache weight per environment to 1–10,000, default 10,000. A card costs one plus one per
  500 characters of text. `MaxContacts` limits distinct IDs per call to 1–5,000. `BatchSize` limits contacts
  per Dataverse query to 1–400. Both default to their maximum. Smaller batches increase request count.
- For one sensitive read on a cached host, call `await context.Contacts.DescribeAsync(ids, TimeSpan.Zero, cancel)`.
  This refreshes the cache. A positive age can tighten the host limit for this call.

## When counts change

Set the lifetime of a polling grant on one scope with
`.PollPresenceFor(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(25))`. Foreground polls allow
1–15 seconds, hidden polls 1–90 seconds. The defaults are 15 and 90. Other limits below still apply.
Zero disables renewals from that kind of poll. An existing grant lasts until its own expiry.
When none of the allowed scopes accepts hidden polls, the polling client pauses while hidden.
Keep the client interval plus network delay below the chosen lifetime to avoid false departures.
For example, poll every 5 seconds while visible and every 15 seconds while hidden for the lifetimes above.
Disabling hidden polling presence does not disconnect a stream or prevent a client claiming to be visible.
Use the client's hidden-tab settings to stop following while hidden. Never authorize work from visibility alone.

- A stream counts after the contact and the scope pass their checks. Portaqor normally publishes
  presence before `onReady`, waiting at most one second. A slow check or database can delay visibility.
  Closing the last stream removes its lease, after a short wait if the scope [announces changes](#keep-the-count-current).
  Checks renew it about every 28 seconds, or every 25 seconds if the scope announces changes and 23 seconds if it has details. A held or
  revoked grant stops contributing when the change reaches the database.
- Behind a buffering proxy, the current browser client signals an ongoing follow on each poll with
  `Accept: application/json; presence=1` on `POST /v1/{site}/events`. An ordinary JSON request
  doesn't count. Each authorized poll renews a lease for up to 15 seconds. Closing the page,
  signing out or freezing the tab stops renewals. A tab in the background normally asks every 30 seconds with
  `presence=2`, which renews the lease for up to 90 seconds. Scopes with details, conversations or `EndsWithPresence`
  cap the lease at 30 seconds. The server returns `shortLease: true` so the client asks again after 15 seconds.
  If the browser suspends timers for longer than the lease, the viewer leaves. A polling lease may remain until it expires.
  Overlapping polls and streams still count once. Older clients that poll without the signal are omitted.
  Each instance tracks polling for up to `Live.StreamsPerInstance` site and contact pairs, with
  up to `Live.TopicsPerContact` keys each. Extra keys can still receive events while absent from counts.
- An open stream renews its lease up to token expiry or 30 seconds from its authorization check. If the scope announces changes,
  it lasts up to 2.5 seconds longer, so a slow check is not taken for a departure. With details or state tied to presence it does not. If a host
  crashes, reads ignore expired rows immediately. A separate [wait after closing](#return-after-navigation) can keep
  a conversation participant listed for longer. Database failover can temporarily clear presence.
  [Personal data](personal-data.md) describes retention, export and erasure.

A subscription shows interest in a page. It cannot prove that a person is looking at it.
Use the normal permission and concurrency checks for every edit. Keep secrets and personal details
out of keys, and restrict free-form page keys to the set your application allows.

## Talk on a record

A scope can let signed-in viewers talk on a record while they work on it. Use a scope whose viewers may
see that others are there. Each viewer gets an opaque reference for this key, site and visit. A reload
within the leave delay keeps that reference. A later visit gets a fresh one.

```csharp
p.Scope("order-chat").OnRecord("smp_order").Allow(Rule.Baseline())
    .Conversations<Note>(keep: 50, idle: TimeSpan.FromHours(1));

public sealed record Note([property: System.ComponentModel.DataAnnotations.MaxLength(500)] string Text);
```

This enables presence counts and lets viewers on this site talk to everybody on the key or to a
private group. Each viewer sees up to 50 entries sent since joining the conversation. To share
earlier messages too, explicitly select `History = ConversationHistory.Retained`.
Portaqor checks the scope and the contact on every call. It checks each message like operation input.

### Choose who sees earlier messages

Give `Conversations` a third argument to set the rules. Pass one `ConversationOptions` for the whole
scope, or a function that chooses by environment, site, scope and key. For example, these two conversations
share a scope. A newcomer to the handover sees the retained entries. A newcomer to the review sees
only entries sent after joining.

```csharp
var handover = new ConversationOptions { History = ConversationHistory.Retained };
var review = new ConversationOptions
{
    History = ConversationHistory.SinceJoin,
    Invitation = ConversationInvitation.JoinOnFirstUse,
    KeepAtMost = 10,
    IdleAtMost = TimeSpan.FromMinutes(5),
    End = ConversationEnd.Starter,
    MinParticipants = 2,
    RequireAllRecipients = true,
    MaxPrivateParticipants = 4,
    MaxMessageBytes = 1024
};
p.Scope("team-room").WithoutRecord("The team has two shared rooms.").Allow(Rule.Roles("Team"))
    .Conversations<Note>(keep: 25, idle: TimeSpan.FromMinutes(30), choose: room => room.Key switch
    {
        "handover" => handover,
        "review" => review,
        _ => null
    });
```

The function runs on the host after the scope check, on every conversation request. Return null to
deny the request. Use a fast, deterministic choice across all instances. A key comes from the page.
Check access with the scope rule and choose the policy for the **exact** key the application allows.
For a whole scope with the review settings, use `Conversations<Note>(25, TimeSpan.FromMinutes(30), review)`.

- The handover uses `ConversationHistory.Retained` to give new viewers up to `keep` entries.
- With the default `SinceJoin`, reading, opening or sending in an existing public conversation joins it. Following
  the record alone does not. The server orders this join with sends. It omits earlier messages and
  their unread count, and numbers the first subsequent message 1 for that visit. The numbers can
  therefore differ between viewers.
- By default `ConversationInvitation.JoinWhenInvited` includes the first message for selected viewers.
  With `ConversationInvitation.JoinOnFirstUse`, an invitee can discover the group without joining.
  The first private read, open or send joins that visit. Earlier entries are hidden, and an unopened
  invitation alone cannot keep the group alive. Reserve the group with `join()` and let the others
  join before sending if everyone needs to see the first entry.
- The example keeps at most ten messages for the review and ends it after five minutes without a send.
  The handover uses the registration's 25 messages and 30 minutes. A selector may shorten either limit.
- This review requires two participants. Reserve it and wait until another person joins before the
  first send. Once it contains a message, the server stops returning the history as soon as fewer than
  two participants remain. A newcomer cannot bring it back. Set `MinParticipants = 1` (the default)
  to let one person keep it open.
- To delete messages when a participant disconnects, set `MinParticipants = 2` and
  `.LeaveAfter(TimeSpan.Zero)`. The server checks the minimum and deletes the room in the same
  transaction that removes the last stream lease. With a leave delay it checks again as the delay
  ends. A second tab or a return within the delay keeps the visit. The regular sweep handles
  polling leases, crashed instances and busy rows about every two seconds after expiry.
- In a public `Retained` room, participants include the viewers present when the room was opened,
  updated or joined. `SinceJoin` counts joined visits. In a private group the invitation rule decides
  when somebody joins. Multiple tabs count once. A visit stays present through the configured leave delay.
- Tabs share the visit, including a reload within the leave delay. After all of a contact's leases
  expire, that contact starts a fresh visit. A new reference cannot open the old private group.
  Closing one conversation handle leaves the page's presence intact.
- Use `await chat.join()` to reserve a conversation before anyone sends. A read of an empty key
  reserves nothing. In a `SinceJoin` room a listener who wants the first entry must join before it
  is sent. A send starts the conversation automatically when needed.

See the [server options](../contracts.md#conversation-requests) for audience, read marks, end permissions
and limits. Upgrade every instance together, or drain conversations first. Older hosts that stored all
messages together cannot join rooms that store one row per message. They can still start separate
conversations with their old rules. Changing history, invitation timing, retention, minimum participation,
visibility of times or tracking of read marks can also select a different room. Enabling or disabling
author lookup, participant lookup or change callbacks selects a separate room so that the new policy
applies from the first visit. End old rooms or let them expire before switching back.

### Keep consent and end a conversation from the host

Choose the rules in server code. This example lets the contact who ended a private group decide
when to start it again. A new tab or visit does not bypass the check. The server compares the sorted
contact IDs of the group, independent of viewer references. In a public conversation the recipient
list is empty. The decision runs under the opening lock, so keep it fast and free of side effects.

```csharp
var options = new ConversationOptions
{
    CanOpen = opening => opening.Recipients.Count == 0
        || opening.Previous?.ContactId is not { } last
        || opening.ContactId == last,
    RememberEndFor = TimeSpan.FromMinutes(10),
    AllowServerEnd = true,
    ResolveAuthors = true,
    OnChange = (services, change, token) =>
        services.GetRequiredService<IConsentStore>().ObserveAsync(change, token)
};

public interface IConsentStore
{
    Task ObserveAsync(ConversationChange change, CancellationToken token);
}
```

Pass the options to `Conversations<T>` or return them for selected keys. Register `IConsentStore` with the host. Use `change.Id` to identify a conversation and `change.Number` to ignore duplicate callbacks.
`Opened` and `Left` include a viewer reference. Clear consent on `Ended` (a participant ended it),
`Server` (a handler ended it), `Empty` (too few participants), `Idle` and `Erased`. A participant end
identifies the ender's visit in `change.Viewer`. The next opening decision can also see the ender's
contact ID. The page never receives those server decisions.

- With `CanOpen`, the server remembers ends for the room's idle interval by default. Choose zero to
  forget immediately or a duration of at most one day. Erasure removes the associated end history.
- With a per-key selector the worker checks the current options again before every delivery. Returning
  null, invalid options or no `OnChange` handler discards that change without a callback. Keep the
  selector and handler available for as long as your application needs pending changes.
- A callback runs in a new service scope after commit. Changes for one conversation are delivered in
  order. Allow for retries after a failure or a lost worker. Return within 15 seconds and honor the
  cancellation token. Pending changes expire after one day by default. Shorten this with `ChangeRetention` down to one second.
- Lifecycle records, author references and pending callbacks use unlogged tables. A database crash or
  failover clears them with the rooms. Give application consent its own expiry and check it independently
  if opening a new room needs durable authorization.

In an event handler, call `await context.Live.Conversations.EndAsync("order", orderId, null, cancel)`
to end every room on that key on the handler's primary site. Pass a conversation ID instead of null
to close one room safely even if a replacement has since opened. The end commits with the handler's work.

To include people who read without posting, explicitly set `ResolveParticipants = true` and call
`await context.Live.Conversations.ParticipantsAsync("order", orderId, roomId, cancel)`. The host records
the mapping on membership changes, including invitations that count as joins. It is not a read receipt.
The mapping is server-only and lasts until the room ends, even for visits that have left. Leave it off
when only authors need to be identified. The two lookups have separate permissions.

To resolve a departed author, call `await context.Live.Conversations.AuthorsAsync("order", orderId, roomId, cancel)`.
The returned dictionary maps sending visits to contacts for the life of that room, even after the
entry falls out of the retained list. Keep the mapping on the server. All three actions are disabled by
default and require access to the scope.

### Return after navigation

The default five-second wait covers a quick reload. If people often leave for three minutes to check another record,
allow them five minutes to return to this conversation scope.

```csharp
p.Scope("desk-chat").OnRecord("smp_order").Allow(Rule.Baseline())
    .Conversations<DeskMessage>(keep: 20, idle: TimeSpan.FromMinutes(15))
    .LeaveAfter(TimeSpan.FromMinutes(5));

public sealed record DeskMessage(string Text);
```

- Only conversation scopes allow more than 30 seconds, up to five minutes. Each instance waits after its last
  stream for this contact and key disconnects. It does not extend an open stream, a polling lease, a server restart window or a permission grant.
  A return needs a fresh access check on the same site, scope and key, even on a different instance.
- During the wait, a contact still counts as present with the same reference. A private send can reach their conversation
  during this time. Presence-based cleanup of conversations and state also waits. Keep the default or choose zero
  if that tradeoff is unsuitable. The wait can outlast the previous token. Page details expire within 30 seconds
  of disconnection.
- A wait never extends a conversation's idle limit. Choose an idle limit longer than the expected time between sends.
  An explicit end or erasure still applies. After the last lease expires, a new visit has a new reference.

### Follow the conversation on a page

```js
const view = client.mount({ scopes: [{ name: 'order-chat', key: orderId }] }, { onError: showError });
const chat = view.conversation('all', current => {
  transcript.textContent = current.entries.map(entry => entry.data.text).join('\n');
  badge.textContent = String(current.unread);
});
await chat.send({ text: 'Can we review the delivery date?' });
```

- With a callback the client reads on opening and about every five seconds while the page is active.
  Each open callback uses about 12 requests per minute when active. Close handles you no longer display.
  Choose the interval in seconds with `view.conversation('all', showChat, { pollInterval: 15 })`.
  Use 1 to 3600, or 0 to refresh only on demand. Without a callback the handle is always manual.
  Use `await chat.read()` for an update. A read leaves the unread count alone.
  With marks enabled, once the person has seen the entries, call `await chat.markRead()`. Their other tabs see that mark on
  their next read. `unread` counts only retained messages from others.
- Offer the references from `chat.viewers` except `chat.me`. Give the selected references to
  `view.conversation(selected, showPrivate)`. The sender joins automatically. Each participant can
  open the same conversation with the corresponding list from `chat.private`. Nobody else receives
  an event, a list entry or a change to their unread count.
- A private send checks whether another selected viewer is present. In the review above, every
  selected viewer must still be present. Handle a `conflict` with reason `viewer_left` by refreshing
  the group and letting the user choose who should receive the message. A successful send confirms
  storage. It cannot prove that the recipients saw the message.
- `entry.at` gives the database send time in UTC. The host can omit it with `ShowTime = false`.
  This hides it on the page. The database keeps the time for the life of the entry.
- A send gets its own request UUID. For a manual retry pass the same UUID as the second argument of
  `send` within the same conversation. A retry can never restore an entry that fell off the list.
- `chat.close()` stops this handle and clears its copy. `view.close()` also releases the subscription.
  By default any participant can use `await chat.end()` to delete the current conversation for everybody. Clear
  your display too. Other pages can still have copies until they read again.
- Conversations end below the configured participation minimum or when the chosen idle time passes.
  Neither reads nor read marks extend the idle time. Even with the stream open, a hidden or idle page
  skips automatic conversation reads. The default leave delay is five seconds. A crashed instance
  leaves open-stream leases for at most 30 seconds. An already closed stream can have a longer return window.
  A database crash or failover loses the conversations. Exclude unlogged tables from
  [dumps](backup-and-restore.md).

The [wire format](../contracts.md#conversation-requests) gives the limits and the fields for each action.
Always display message text with `textContent`.

### Check unread counts on one record

For several collapsed panels, keep one summary handle on the view. With the default five-second
interval, a common room and four private groups together use about 12 requests per active minute.
These checks have a [separate allowance](../contracts.md#unread-conversations-on-one-key) so
the person can still send. Close each conversation handle when its panel closes.

```js
const badges = view.unread(counts => {
  roomBadge.textContent = String(counts.all);
  for (const { viewers, unread } of counts.private) showBadge(viewers, unread);
}, { pollInterval: 5 });
```

Pass a group's `viewers` to `view.conversation(viewers, showPrivate)` when the user opens that
panel. A summary never joins a conversation or marks messages read. An invitation that requires
first access stays at zero until the recipient joins and others send new messages. The host can
disable summaries with `TrackUnread = false`.

Use `badges.read()` for an immediate update. Without a callback or with `pollInterval: 0` it only
refreshes on request. Automatic reads pause while hidden or idle. `badges.close()` stops checking
and clears the counts. Closing the view also closes the handle. Clear the displayed counts on
refusal or close. Upgrade all API instances before enabling this helper.
