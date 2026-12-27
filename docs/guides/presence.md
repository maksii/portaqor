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
connected to different instances. This includes the caller if they are following. Joining and
leaving do not send a notification. To show a fresh count after an edit, read the count in
the save handler and [send a message](live-updates.md) to that scope and key. The
[sample case module](../../samples/Sample.Host/Cases/CaseModule.cs) does this.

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

## When counts change

- A stream counts after the contact and the scope pass their checks. Portaqor normally publishes
  presence before `onReady`, waiting at most one second. A slow check or database can delay visibility.
  Closing the last stream removes its lease. Checks renew it about every 28 seconds. A held or
  revoked grant stops contributing when the change reaches the database.
- Behind a buffering proxy, the current browser client signals an ongoing follow on each poll with
  `Accept: application/json; presence=1` on `POST /v1/{site}/events`. An ordinary JSON request
  doesn't count. Each authorized poll renews a lease for up to 15 seconds. Closing the page,
  signing out or suspending the tab stops renewals. A polling lease may remain until it expires.
  Overlapping polls and streams still count once. Older clients that poll without the signal are omitted.
  Each instance tracks polling for up to `Live.StreamsPerInstance` site and contact pairs, with
  up to `Live.TopicsPerContact` keys each. Extra keys can still receive events while absent from counts.
- A lease ends no later than token expiry or 30 seconds from its authorization check. If a host
  crashes, reads ignore expired rows immediately. Database failover can temporarily clear presence.
  [Personal data](personal-data.md) describes retention, export and erasure.

A subscription shows interest in a page. It cannot prove that a person is looking at it.
Use the normal permission and concurrency checks for every edit. Keep secrets and personal details
out of keys, and restrict free-form page keys to the set your application allows.
