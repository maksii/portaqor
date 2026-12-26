# Live updates

An open page learns that a row changed, a job made progress or a colleague is typing. One stream per tab carries all of it.

Register a scope, and announce each change:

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

Follow it on the page with the [browser client](../../src/client/README.md#live-updates):

```js
portaqor.follow({ scopes: [{ name: 'case', key: caseId }] }, { onReady: read, onChanged: read, onReset: read });
```

A change event carries no data: the page reads the row again with an operation. The rule of the scope is asked for each
receiver, and again about every 30 seconds.

You can also [send messages and keep shared state](../contracts.md#live-updates), such as who is editing a field. Shared
state protects no data.

For changes made in Dataverse or another system, register a [webhook](integrations.md#dataverse-webhooks) or a
[catch-up](integrations.md#catch-up).

## Limits

- Serve over HTTP/2, or several open tabs block further calls.
- A proxy must not buffer the stream. If it does, the page asks every 5 seconds.
- A contact has 10 streams on each instance, and an instance 5,000.
- A visitor can follow one job, with its key.
- A page that was away for more than 10 minutes, or missed too much, gets `reset` and reads the current state.
- Following a row asks Dataverse about every 30 seconds for each contact, also while nothing happens. Count this against
  your [request limits](https://learn.microsoft.com/power-apps/developer/data-platform/api-limits).

The settings are under [`Live`](../contracts.md#workers-live-updates-and-files).
