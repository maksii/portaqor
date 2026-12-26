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

## Schedule a job

This report can start up to 20 minutes late on a weekday. A retry always uses the same reporting date.

```csharp
p.Job<None, ReportDate>("daily.report")
    .WithoutRecord("One report for the whole site.")
    .Allow(Rule.Systems())
    .Handle((context, _, _) =>
    {
        if (context.Schedule?.DueAt is not { } due)
            throw new PermanentJobException("This report needs a scheduled date.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var local = TimeZoneInfo.ConvertTime(due, zone);
        return Task.FromResult(new ReportDate(DateOnly.FromDateTime(local.DateTime)));
    });

p.Schedule("weekday-report", "0 8 * * MON-FRI", "Europe/Berlin")
    .Starts("daily.report", None.Value)
    .StartWithin(TimeSpan.FromMinutes(20));

public sealed record ReportDate(DateOnly Day);
```

When the clocks jump forward, a skipped daily time moves to the first valid instant. A repeated daily time runs once.
Intervals such as every half hour can run through both hours. `DueAt` is UTC. `Skipped` counts earlier occurrences
left out after downtime. To run once even after a longer outage, replace `StartWithin` with `MissedRuns(Missed.RunOnce)`.

**Run now** starts a separate job without changing the next due time. It has `IsManual` set and no `DueAt`.
The example rejects that case because it needs a date. Other jobs, including child jobs and jobs stored by older
versions, can have a null `Schedule`. During an upgrade only the active definition can start a manual run.

The first site in `OnSites` owns the schedule. Keep it first across deployments. Moving it creates a different
schedule, so stop the old workers and finish outstanding runs before changing ownership. A new job definition
with the same cron and time zone keeps its next due time.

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

## Retry or submit again

**Retry failed job** continues a failed job with its saved steps. Use it after fixing the cause of a failure.

**Resubmit as new job** creates a new job. Choose this only when the work is safe to repeat from the beginning, such as
rebuilding a report. Add `.Resubmittable()` before `.Handle(...)` to offer this action to staff. Every step gets a
new idempotency key. Previous answers to waits stay with the original job.

Only a signed-in contact's successful or failed job qualifies. Its site, input version and target row must still
match the registration. Portaqor validates the input and checks the contact's current access before queuing and
again at execution. Public jobs and jobs with files cannot opt in. The original and replacement have separate
references and link to each other. Once a replacement exists, staff cannot retry or resubmit the original.

During an upgrade, route staff to updated instances before retrying or resubmitting jobs. Older staff hosts do
not check the current schedule lock or show the replacement link. On rollback, leave the upgraded schema in
place. It prevents an older host from requeuing an original that already has a replacement.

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
outage of Dataverse or another system does not use up attempts. Staff manage jobs on the
[staff page](operations.md#the-staff-page).
