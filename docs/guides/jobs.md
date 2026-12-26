# Jobs

A job runs work that continues without the page, such as an import or a long approval. It is stored in PostgreSQL in the
same transaction as the request that starts it.

Register it:

```csharp
p.Job<CloseCase, None>("case.close")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Writes("smp_closereason")
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("close", (_, stop) =>
            context.Record.UpdateAsync(new { Smp_CloseReason = input.Reason }, stop), cancel);
        return None.Value;
    });

public sealed record CloseCase(Guid CaseId, [StringLength(200)] string Reason);
```

Start it from the page with the [browser client](../../src/client/README.md#jobs):

```js
const job = await portaqor.startJob('case.close', { caseId, reason });
const end = await job.finished(state => { status.textContent = state.step ?? state.state; });
```

A handler starts one with `context.Jobs.StartAsync`, and a [schedule](../contracts.md#schedules) with `p.Schedule`. All
options are in the [reference](../contracts.md#jobs).

## Write a safe handler

A job runs at least once. When an instance stops, the handler starts again from the top.

- Put each effect into a step with `context.StepAsync`. A finished step is not run again.
- A step can still run twice. Give other systems its `IdempotencyKey`, and change rows by key.
- Pass the cancellation token on. Cancelling works through it.
- Report progress with `context.ReportAsync`.
- Throw `PermanentJobException` when trying again cannot help. The page sees its message.

## Waiting, files and visitors

| You need | Use |
| --- | --- |
| An approval or another answer | [`context.WaitForAsync`](../contracts.md#waiting-for-input), outside steps. The page calls `job.sendInput` |
| An uploaded file | `AcceptsFile`, see [Files](files.md#files-for-jobs) |
| Others than the starter to watch, cancel or answer | `Watch`, `Cancel` and `Input` with a rule |
| Changed input of a job that is already stored | A higher version and [`FromVersion`](../contracts.md#versions-of-a-job) |

## Jobs of visitors

A visitor's job has a random key, and only this key opens it, until a day after it ends.

A public job with `OnList` gets no rows after its start: `context.List` returns nothing, without an error. Use `OnRecord`,
or read with `context.AsApplication` and filter the rows yourself.

## Limits

| Limit | Default |
| --- | --- |
| Jobs at once on an instance | 8 |
| Running jobs of one contact | 2 |
| Unfinished jobs of one contact | 20 |
| Attempts | 5 |
| Time of one attempt | 1 hour |

Change them with the [`Workers` settings](../contracts.md#workers-live-updates-and-files) and on the registration. An
outage of Dataverse or another system does not use up attempts. Staff can start a `failed` job again on the
[staff page](operations.md#the-staff-page).
