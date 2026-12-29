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

Add an operation `case.editors` that counts this scope, as `case.viewers` does above. Handle `onPresence` and read
the count again. The event holds only the scope and key, so your operation still decides who sees a number or a name.

```js
const editors = client.mount({ scopes: [{ name: 'case-editors', key: caseId }] }, {
  read: signal => client.run('case.editors', { caseId }, { signal }),
  onData({ count }) { viewers.textContent = String(count); },
  onPresence: () => editors.refresh()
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

## When counts change

- A stream counts after the contact and the scope pass their checks. Portaqor normally publishes
  presence before `onReady`, waiting at most one second. A slow check or database can delay visibility.
  Closing the last stream removes its lease, after a short wait if the scope [announces changes](#keep-the-count-current).
  Checks renew it about every 28 seconds, or every 25 seconds if the scope announces changes. A held or
  revoked grant stops contributing when the change reaches the database.
- Behind a buffering proxy, the current browser client signals an ongoing follow on each poll with
  `Accept: application/json; presence=1` on `POST /v1/{site}/events`. An ordinary JSON request
  doesn't count. Each authorized poll renews a lease for up to 15 seconds. Closing the page,
  signing out or freezing the tab stops renewals. A tab in the background asks every 30 to 60 seconds with
  `presence=2`, which renews the lease for up to 90 seconds. A polling lease may remain until it expires.
  Overlapping polls and streams still count once. Older clients that poll without the signal are omitted.
  Each instance tracks polling for up to `Live.StreamsPerInstance` site and contact pairs, with
  up to `Live.TopicsPerContact` keys each. Extra keys can still receive events while absent from counts.
- A lease ends no later than token expiry or 30 seconds from its authorization check. If the scope announces changes,
  it lasts up to 2.5 seconds longer, so a slow check is not taken for a departure. If a host
  crashes, reads ignore expired rows immediately. Database failover can temporarily clear presence.
  [Personal data](personal-data.md) describes retention, export and erasure.

A subscription shows interest in a page. It cannot prove that a person is looking at it.
Use the normal permission and concurrency checks for every edit. Keep secrets and personal details
out of keys, and restrict free-form page keys to the set your application allows.
