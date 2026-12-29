# Jobs

Use a job when work needs to continue after the user closes the page. A worker can process an import in batches,
wait for a manager's approval or generate a report on a schedule. Portaqor saves the job in PostgreSQL in the
same transaction as the result of the request that started it.

## Start a job from a page

Register a handler and call `.StartableByPages()`. The example below defines a new `case.close` job. It
assumes a text column named `smp_closereason` on `smp_case`. The job checks that the contact can write to
the case and saves the reason for closing it in a named step.

To try a job in the [local sample](try.md) without adding a column or handler, use
[`case.checklist`](../../samples/Sample.Host/Cases/CaseModule.cs) with `{ caseId, checks: 2, seconds: 1 }`.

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

On the page, pass the case ID and reason to the [browser client](../../src/client/README.md#jobs).
Use a status element to show progress.

```js
const progress = document.getElementById('job-status');
const job = await portaqor.startJob('case.close', { caseId, reason });
const end = await job.finished(state => { progress.textContent = state.step ?? state.state; });
progress.textContent = end.message ?? end.state;
```

Starting the job gives the page a handle. `finished` reports progress and waits for a [final state](../contracts.md#job-states).
Save `job.id` to reopen it later with `portaqor.job(id)`. A .NET handler can also start a job with
[`context.Jobs.StartAsync`](../contracts.md#jobs).

If a page can reload before it gets the job ID, opt in to [named job storage](../../src/client/README.md#resume-a-job)
with `jobStorage`. Start the job with `{ remember: 'close' }` and call `await portaqor.resumeJob('close')`
when the page loads. For a pending start the client [looks up the original key](../contracts.md#recover-a-job-start)
without submitting the input or file again. Recovery depends on the saved key and its retention period.
Pass a callback to distinguish a pending start from an empty slot.

```js
let pending = false;
const restored = await portaqor.resumeJob('close', () => { pending = true; });
if (restored) showProgress(await restored.state());
else if (pending) showWaitingForConfirmation();
```

While confirmation is pending, keep the submit button disabled. `resumeJob('close', { wait: true, signal })`
[asks again](../../src/client/README.md#resume-a-job) until the start is confirmed or the signal ends the wait.
An empty result does not prove that the original start failed. Check the business record before
forgetting an unresolved start or submitting another job.

## Run one job at a time

Two people can export the same order within a second, and each request has its own idempotency key. Name what
must not run twice:

```csharp
p.Job<ExportOrder, None>("order.export")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Watch(Rule.Baseline())
    .OneAtATime(input => input.OrderId)
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("send", (step, stop) => SendAsync(input.OrderId, step.IdempotencyKey, stop), cancel);
        return None.Value;
    });

static Task SendAsync(Guid orderId, string key, CancellationToken cancel) => Task.CompletedTask; // Your export.

public sealed record ExportOrder(Guid OrderId);
```

While the first export is unfinished, `startJob` gives the second person the same job, and `job.existing` is true.
Here everybody who can read the order may watch the export. With the default `Watch` rule only the person who
started it can, and others get `conflict`. The rule also covers handlers, schedules and staff.
See [all cases](../contracts.md#one-job-at-a-time). When jobs of other types or operations change the same record, use
[`Exclusive`](../contracts.md#work-that-must-not-overlap).

```js
const job = await portaqor.startJob('order.export', { orderId });
if (job.existing) progress.textContent = 'This export is already running.';
await job.finished(state => { progress.textContent = state.step ?? state.state; });
```

**When `job.existing` is true, the new input and uploaded file are discarded.** By default, only the key
has to match. For example, another person's selection or file can be the one being processed.
Keep the order ID as the key to prevent two imports for the same order. Choose how to handle a second start.

- `.OneAtATime(input => input.OrderId, WhenRunning.RefuseDifferentInput)` returns HTTP 409 `conflict`
  if the typed input, job version, uploaded file name or file content differs.
- `.OneAtATime(input => input.OrderId, WhenRunning.Refuse)` returns the same conflict even for identical
  input. Use this when a caller should learn nothing about whether the selection or file matched.

A retry with the same request key and content still gets its original answer.

### Let other uploads run during a decision

**By default `Exclusive` keeps the key throughout `WaitForAsync` and `TryWaitForAsync`.** One person taking
a day to choose rows could block all other imports for the same language for a day. To let the next file reach
validation, use `WhenBusy.Queue` and release the key for that decision. Each upload needs its own job, so give each
one its own request key and leave out `OneAtATime`.

```csharp
p.Job<ImportFile, None>("report.import")
    .WithoutRecord("Staged import")
    .Allow(Rule.SignedIn())
    .StartableByPages()
    .Input<Selection>("selection")
    .Exclusive("language", input => input.LanguageId, WhenBusy.Queue)
    .ReleaseLockWhileWaiting("selection")
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("validate", (_, stop) => ValidateAsync(input.BatchId, stop), cancel);
        var answer = await context.WaitForAsync<Selection>("selection", TimeSpan.FromHours(20), cancel);
        await context.StepAsync("apply", (step, stop) => ApplyAsync(input.BatchId, answer.Value, step.IdempotencyKey, stop), cancel);
        return None.Value;
    });

static Task ValidateAsync(Guid batchId, CancellationToken token) => Task.CompletedTask;
static Task ApplyAsync(Guid batchId, Selection chosen, string key, CancellationToken token) => Task.CompletedTask;

public sealed record ImportFile(Guid LanguageId, Guid BatchId);
public sealed record Selection(int[] Rows);
```

The example assumes the file is staged already. With a temporary file, [release it](../contracts.md#release-the-file-of-a-job)
after validation if the wait could outlast it. The job reacquires the key before resuming. Check for changes to
the rows in `ApplyAsync` before writing. Call `.ReleaseLockWhileWaiting()` without names to release for every
input. An immediate answer, delay, retry or poll keeps the lock.

## Schedule a job

Queue a report at 08:00 on weekdays in Berlin. Use the scheduled time to choose the reporting date so a
retry after midnight still covers the right day. The scheduler has 20 minutes to **queue** this job.
It can start running later if all workers are busy.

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

For a job that works on one record, include its ID in the scheduled input and use
`OnRecord("smp_case", input => input.CaseId, Privilege.Read)`. The scheduler saves the row
when it queues the job, before the worker runs any custom access checks.

### Missed runs

Suppose the service stops before Monday's report and comes back on Tuesday. PostgreSQL checks the time
after it locks the schedule. If no earlier run is still active, the result depends on when that check happens.

| Time in Berlin | What happens with this schedule |
| --- | --- |
| Tuesday 08:15 | Portaqor queues Tuesday's report. `Skipped` is 1 for Monday. |
| Tuesday 08:21 | Both reports are skipped. The next run is Wednesday at 08:00. |

The default window is five minutes. To queue the **latest** report even after a longer outage, replace
`StartWithin` with `MissedRuns(Missed.RunOnce)`. Neither option queues a separate job for each missed day.
If a previous run is unfinished, the scheduler skips the overlapping occurrence.

`DueAt` is in UTC. When clocks move forward past a daily run, the scheduler uses the first valid instant.
A repeated daily time runs once. An interval such as every half hour can run through both hours.

### Manual runs and deployments

On the [staff page](operations.md#intervene-in-a-job), **Run now** adds a separate run without changing
the next due time. It sets `IsManual` and leaves `DueAt` null, so the report above rejects it. Child jobs,
unscheduled jobs and jobs stored by older versions can have a null `Schedule`.

During an upgrade, only the active definition can start a manual run. A new definition with the same cron
expression and time zone keeps the next due time. The first site in [`OnSites`](../contracts.md#schedules)
owns the schedule. Keep it first across deployments. Changing the owner creates a different schedule, so stop the
old workers and finish outstanding runs before switching.

### Notify case managers on a schedule

This example sends a weekday reminder to the `Case Manager` and `Supervisor` web roles on the
`customers` site. Use the exact web role names from your portal. A stream matching both roles receives
one message. The page can use it to reload the contact's pending cases through an authorized operation.

```csharp
p.Message<CaseReminder>("case.deadline");
p.Job<None, None>("case.remind")
    .WithoutRecord("Remind managers to review upcoming deadlines.")
    .Allow(Rule.Systems())
    .OnSites("customers")
    .Handle(async (context, _, cancel) =>
    {
        var audience = new LiveAudience(roles: ["Case Manager", "Supervisor"]);
        await context.StepAsync("notify", (_, stop) => context.Live.SendAsync(
            audience, new CaseReminder("Review upcoming case deadlines."), stop), cancel);
        return None.Value;
    });
p.Schedule("case-reminders", "0 9 * * MON-FRI", "Europe/Berlin")
    .OnSites("customers")
    .Starts("case.remind", None.Value);

public sealed record CaseReminder(string Text);
```

For a reminder about one person's pending work, use `new LiveAudience(contacts: [assigneeId])` with
the contact ID from a trusted lookup. Combining roles and contacts reaches anyone matching either.
Keep sensitive case details out of the notice. Default [live updates](live-updates.md) reach connected streams
and support short reconnects. For a reminder that can wait for the next visit, register
`p.Message<CaseReminder>("case.deadline", LiveDelivery.OneActiveTab)` instead and
[subscribe to the type](live-updates.md#notify-one-active-tab). Keep pending work in your application
so the page can still load it after the reminder expires.

Portaqor stores the message and any child jobs started in the same step together with the step result.
A retry skips a saved step. A new scheduled occurrence or a manual run can send a new notice.

For jobs started by [incoming events](integrations.md) or schedules, the job's first site must still
belong to the caller or schedule. Updated workers use only sites allowed both when the job was queued
and by the current registrations. A child job can narrow that set with `OnSites`. Jobs stored before
Portaqor recorded their sites use the current registrations. Older workers ignore the saved sites,
so finish the [upgrade](upgrade.md) before relying on these restrictions.

## Write a safe handler

Workers can run your handler more than once. After a restart, retry or wait, execution begins at the top.

- Give each change a stable name in `context.StepAsync`. A finished step returns its saved result.
- Plan for a crash between a successful external change and saving the step. The next attempt repeats that
  step. Create a Dataverse row with `context.StepId("tracking-row")` as its ID: the next attempt
  [finds the row](../contracts.md#choose-the-id-of-a-new-row) instead of creating a second one. Pass
  `step.IdempotencyKey` to other systems, or use a unique key on the row.
- Pass the cancellation token to each call so a running job can stop when asked.
- Report progress with `context.ReportAsync`. Up to 1,024 bytes of compact UTF-8 JSON reach pages following the job with the live update.
  Set a smaller per-job limit with `.LiveProgressData(maxBytes: 256)`. Above the limit, `state.dataOmitted`
  is `true` and the page can read the data with `job.state()`. Use `.LiveProgressData(0)` to keep data out
  of new jobs' events entirely. Percent, step text and state remain visible. Anyone allowed to watch the job
  can still read the full report on demand. Keep sensitive information out of the step text.
  The setting at submission caps later live and replayed reports. A stricter current setting also applies on
  output. A host with a custom limit omits data from older events that do not identify their job type.
  Upgrade all workers and readers together. Jobs submitted before the change can still store event data
  under their original limit until they finish and their events expire.
- Throw `PermanentJobException` when another attempt cannot help. The page sees its message. Set `Reason` and `Details` when the
  page must decide something, such as going on without two closed lines. Name failed items with `Key` of `ItemFailure`.
- Throw `PortaqorException.InvalidField` or `InvalidFields` when a field of the input is wrong. The job ends, and the page
  shows the messages of `end.fields` beside its fields.

Set the number of attempts with `.Attempts(3)` and the pauses with
`.RetryDelays([TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(2)], jitter: 0.1)`.
The last pause repeats if there are more retries. The worker varies these times by up to 10% either way.
Use zero for fixed pauses. When the service is down, `.OutageDelays(Backoff.Every(TimeSpan.FromMinutes(1)), jitter: 0)`
lets the job and its end work check every minute without counting a failure. An explicit `RetryAfter` takes
precedence and jitter can only extend that wait. See [how an attempt ends](../contracts.md#how-an-attempt-ends).

### A job that closes its record

Access is checked again while a job runs. A rule for open cases would stop the job right after it has closed the case. Put such
a condition into `AllowStart`, which is asked only when the job is started or submitted again:

```csharp
p.Job<FinishCase, None>("case.finish")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.Baseline())
    .AllowStart(Rule.Where("statuscode = 1"))
    .Writes("statuscode")
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("close", (_, stop) => context.Record.UpdateAsync(new { StatusCode = 2 }, stop), cancel);
        await context.Live.ChangedAsync("case", input.CaseId.ToString("D"), cancel);
        return None.Value;
    });

public sealed record FinishCase(Guid CaseId);
```

A page that starts it for a closed case gets `denied` at once. `Allow` still holds during the whole job, so a contact who loses the
web role is stopped. `AllowStart` can hold a condition without a rule about the caller, because `Allow` is asked as well.
For a schedule, the first worker checks `AllowStart` and records success before the handler runs. A retry or a return from a wait
still checks `Allow` and skips the start condition.

## Work with systems that know no request keys

A step that is interrupted runs again. That is safe when the other system recognizes `step.IdempotencyKey`. When it does not, use `StartOnceAsync`,
and ask for the result with `PollAsync`:

```csharp
p.Service("carrier", ServiceSignIn.ApiKey("x-api-key"));
p.Job<ShipOrder, Shipment>("order.ship")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        var carrier = context.Service("carrier");
        var number = await context.StartOnceAsync(
            "ship",
            start: async (_, stop) =>
            {
                using var answer = await carrier.PostAsJsonAsync("shipments", new { order = input.OrderId }, stop);
                answer.EnsureSuccessStatusCode();
                return (await answer.Content.ReadFromJsonAsync<Shipment>(stop))!.Number;
            },
            confirm: async (_, stop) => (await carrier.GetFromJsonAsync<Shipment[]>($"shipments?order={input.OrderId}", stop))!.FirstOrDefault()?.Number,
            every: Backoff.Every(TimeSpan.FromSeconds(5)), confirmFor: TimeSpan.FromSeconds(30), cancel);

        var sent = await context.PollAsync(
            "sent",
            async stop => (await carrier.GetFromJsonAsync<Shipment>($"shipments/{number}", stop))! is { IsSent: true } done ? done : null,
            every: Backoff.From(TimeSpan.FromSeconds(1), max: TimeSpan.FromMinutes(1)), deadline: TimeSpan.FromHours(2), cancel);
        return sent ?? new Shipment(number, false);
    });

public sealed record ShipOrder(Guid OrderId);
public sealed record Shipment(string Number, bool IsSent);
```

`StartOnceAsync` stores `ship/started` before running `start` for a step named `ship`. If the answer or the worker is lost, the next
attempt looks for the work with `confirm`. Immediately before the first probe it stores `ship/confirming`. The `confirmFor` window
begins then, even if a slow start or worker recovery already took a minute. A later crash or retry keeps that deadline.
Portaqor always probes at least once. Reserve both mark names for the step.

What `confirm` finds is the result of the step. If it finds nothing by the deadline, `StartOnceAsync` throws
`PermanentJobException` with `Code` equal to `"outcome_unknown"`. A handler can use
`catch (PermanentJobException error) when (error.Code == "outcome_unknown")` to record partial progress.
An uncaught exception ends the job. [Retry](#retry-or-submit-again) then only looks again, and a fresh job starts the work anew.

- Set `every` separately for each step. Omit it for a first pause of one second that doubles up to ten seconds. The first check is immediate.
- Do one thing in `start`. It runs again only after a failure before anything was sent. Portaqor knows that for `context.Service` and Dataverse, for
  example when no connection was possible. Say it yourself with `NothingHappened` of `PortaqorException`, for example after an answer such as "too busy".
- When `start` throws `PermanentJobException`, or `PortaqorException` with `Invalid` or `Denied`, your code has understood the answer and the job ends.
- For a row in Dataverse choose [its ID](../contracts.md#choose-the-id-of-a-new-row) instead.

`PollAsync` returns null at the deadline, which counts from the first question, also over failures and restarts. Between two questions that are 10 or
more seconds apart, and after half a minute of shorter pauses, the job gives its worker back and the handler runs again from the top. `Unavailable`
counts as no answer yet. A cancellation ends the wait at once. The timeline groups the pauses that released a worker into one
`delayed` entry for that poll, with the number of pauses and the last wake-up time. Polls use no input rows.

## Clean up after the end

An `Exclusive` job hands its key to a matching `OnEnded` in the same transaction. Another job or operation
cannot start work on the key until cleanup ends. A retry or worker loss during cleanup keeps it. A permanent
failure or the last failed attempt releases it, so arrange for staff to check failed cleanup. If the job ended
during a released wait, cleanup must first acquire the key. A notice on its own does not keep it.
Use `.ReleaseLockBeforeEndHandler()` only when cleanup can safely overlap later work.
See [upgrade behavior and lock rules](../contracts.md#work-that-must-not-overlap).

A job can end while none of its code runs: its worker is lost for good, somebody cancels it while it waits, its input comes too late, or the
contact loses access. `OnEnded` runs after each of these ends, and after success.

```csharp
p.Job<CopyOrder, None>("order.copy")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .StartableByPages()
    .NotifyStarter()
    .OnEnded<ReleaseCopy>()
    .Handle(async (context, input, cancel) =>
    {
        var target = await context.StepAsync("reserve", (_, stop) => ReserveAsync(input.OrderId, stop), cancel);
        await context.StepAsync("copy", (_, stop) => CopyAsync(input.OrderId, target, stop), cancel);
        return None.Value;
    });

static Task<string> ReserveAsync(Guid orderId, CancellationToken cancel) => Task.FromResult("A-17"); // Your code.
static Task CopyAsync(Guid orderId, string target, CancellationToken cancel) => Task.CompletedTask;

public sealed record CopyOrder(Guid OrderId);

public sealed class ReleaseCopy : IJobEndHandler<CopyOrder>
{
    public async Task EndedAsync(EndedJobContext context, CopyOrder input, CancellationToken cancel)
    {
        if (context.Outcome is JobEnd.Succeeded || !context.TryGetStep<string>("reserve", out var target)) return;
        await context.StepAsync("release", (_, stop) => ReleaseAsync(target, stop), cancel);
    }

    private static Task ReleaseAsync(string target, CancellationToken cancel) => Task.CompletedTask; // Your code.
}
```

- At startup a worker waits until PostgreSQL has registered its hooks and notices. A cancellation sent directly to the API before then
  can return `unavailable`. Try again when the service is ready.
- Portaqor queues the hook when the job ends. It runs as a job of its own, `ended:order.copy` on the staff page, with up to 10 attempts by default. Like every job
  it can run again after an interruption, so put changes into steps.
- `Outcome`, `Code` and `Reason` say how the job ended, and `TryGetStep` reads the steps that it had finished. `MayHaveStarted` is true for a step of
  `StartOnceAsync` whose work may exist in the other system.
- It works for the application, because the contact can have lost the access. Use `AsApplication` for Dataverse.
- A job that goes on elsewhere, for example after a shutdown, has not ended. Inside a handler `context.StopReason` tells the difference: undo
  something only after `JobStop.Cancelled`.
- A failed job that staff [start again](#retry-or-submit-again) ends once more, and the code runs again. Each hook sees the reason and
  finished steps of its own end, even if the retry has already finished. Retention keeps the job and its data until pending hooks and
  notices have finished.

`NotifyStarter` sends the message `job.ended` to the contact who started the job, also when no page follows it. It holds the job ID, type, state,
code, reason and record, but no input or result. One active tab gets it; pass `LiveDelivery.AllTabs` for all of them. The page
receives it with `follow({ notifications: ['job.ended'] }, { onMessage })`, and `message.data` is `{ jobId, type, state, code, reason, record }`, in which
`code`, `reason` and `record` can be null and `record` is `{ table, id }`. See
[messages to contacts](../contracts.md#live-updates).

Choose outcomes independently. For example, `.OnEnded<ReleaseCopy>([JobEnd.Failed, JobEnd.Cancelled, JobEnd.Denied])`
runs the cleanup only for those ends. A delegate takes the outcomes first, as in
`.OnEnded([JobEnd.Cancelled], UndoAsync)`. Leave out the list to run after every end.

For a sensitive export, send a direct message only after success, with no record reference or failure details.
Use a distinct name to choose delivery and lifetime independently of `job.ended`. Register the direct message
before the job if you want to set its lifetime.

```csharp
p.Message<JobEnded>("export.ready", LiveDelivery.OneActiveTab).KeptFor(TimeSpan.FromMinutes(15));
p.Job<None, None>("report.export")
    .WithoutRecord("Personal report")
    .Allow(Rule.SignedIn())
    .StartableByPages()
    .NotifyStarter(new JobNoticeOptions
    {
        MessageName = "export.ready",
        Outcomes = [JobEnd.Succeeded],
        IncludeCode = false,
        IncludeReason = false,
        IncludeRecord = false,
    })
    .EndAttempts(3)
    .EndLimits(TimeSpan.FromMinutes(2), runningPerSite: 1)
    .EndRetryDelays([TimeSpan.FromMinutes(1)], jitter: 0)
    .Handle((_, _, _) => Task.FromResult(None.Value));
```

All jobs that share a message name must use the same delivery. Only the starting contact can get the notice.
Excluding a field makes it null in the message. It does not change the job state visible to authorized viewers.
The job's [failure disclosure](../contracts.md#operations) also applies. With `FailureDisclosure.CodeOnly`, a
worker preparing a notice or running a hook withholds the reason even if an earlier worker stored it.
Changing the policy does not recall messages already sent or stored for delivery.

The separate job that sends the notice and runs the hook shares one attempt limit, time limit and retry schedule.
The first worker to claim it saves the attempt limit, so later workers keep it even after a worker loss.
During an upgrade, an older worker that claims first uses ten. Finish upgrading workers before relying on new
filters or field choices.

## Show a running job to others

A page follows its own jobs by ID. To let everybody who has the order open see that an export runs, whoever started it, name the scope of the
order and who may see its jobs:

```csharp
p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline())
    .TrackPresence(includeContactIds: true);

p.Job<OrderExport, OrderRows>("order.export")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline()).StartableByPages()
    .ShownOn("order", Rule.Roles("Editor"))
    .Handle(async (context, input, cancel) =>
    {
        await context.ReportAsync(new JobProgress(40, "Reading rows"), cancel);
        return new OrderRows(12);
    });

public sealed record OrderExport(Guid OrderId);
public sealed record OrderRows(int Rows);
```

```js
client.mount({ scopes: [{ name: 'order', key: orderId }] }, {
  onShownJobs: ({ jobs }) => {
    const running = jobs.find(job => job.type === 'order.export');
    exportNote.textContent = running ? `Export is running: ${running.percent ?? 0} %` : '';
    exportButton.disabled = running !== undefined;
  }
});
```

`onShownJobs` gets the updated list when jobs start, report progress or end. When the page opens, reconnects or polls,
the server lists the most recent 50 unfinished jobs per type and record by default. A queued job is visible before a worker picks it up.
If the stream repeats a start already present in the list, the browser client keeps a single entry.

Use `.ShownOn("order", Rule.Roles("Editor"), includeStarter: false, listLimit: 5)` to hide the starter
for this job on this scope and show the five newest jobs in each snapshot. Choose 1 to 50.
Live changes still cover every authorized job. The list can grow between snapshots.
Changing starter visibility changes the subscription address, so jobs queued under the old setting
can disappear from this view. The page can still follow an authorized job by ID.

- Followers see the job's ID, type, percentage and state (`queued`, `running` or `waiting`), never its input, result, step text, messages or
  progress data. A job that has ended is gone from the list, and the list does not say how it ended.
- `startedBy` is the ID of the contact who started it. It defaults to the scope's `includeContactIds` setting.
  Explicit `includeStarter: true` requires `TrackPresence(includeContactIds: true)`. Jobs of systems, schedules and
  visitors have none. Portaqor knows no names, so read the name in an operation that checks what this caller may see.
- The rule of the scope and this rule must both allow the follower. Portaqor asks both again while the page is open, and shared sites ask their own.
- The job and the scope must be about the same table, which the host checks at the start. How the job was started does not matter: by a page, a handler, a
  schedule, an incoming event or staff.
- A job whose worker is lost is `queued` again when another worker notices it, within about 65 seconds. If no worker is left, it disappears within about 75 seconds
  and returns when one goes on with it.
- A page is told about progress at most once a second for each job, and only when the percentage or state changes.
- The list helps people. It does not prevent a second start: use [`OneAtATime`](#run-one-job-at-a-time) for that.

To find the own job of a record after a reload, on any computer, ask for it:

```js
const [job] = await client.jobs({ type: 'order.export', record: { table: 'smp_order', id: orderId }, unfinished: true });
if (job) client.follow({ jobs: [job.id] }, { onJob: showExport });
```

## Waiting, files and visitors

| You need | Use |
| --- | --- |
| An approval or another answer | [`context.WaitForAsync`](../contracts.md#waiting-for-input), outside steps. The page calls `job.sendInput` |
| To go on when nobody answers | [`context.TryWaitForAsync`](../contracts.md#waiting-for-input), which returns null after the deadline |
| Check status in another system | [`context.PollAsync`](../contracts.md#waiting-for-input) with a backoff and deadline |
| Schedule a longer pause | [`context.DelayAsync`](../contracts.md#waiting-for-input) outside `StepAsync` only. Allow about 5 seconds as a practical minimum. Each pause ends the attempt and adds timeline rows. The handler restarts from the top |
| An uploaded file | `AcceptsFile`, see [Files](files.md#files-for-jobs) |
| To wait for days after the file was used | [`context.ReleaseFileAsync`](../contracts.md#release-the-file-of-a-job) |
| Another attempt at a certain time | [`RetryAfter`](../contracts.md#how-an-attempt-ends) of the exception |
| No second job for the same record | [`OneAtATime`](#run-one-job-at-a-time) |
| No other job or operation on the same record meanwhile | [`Exclusive`](../contracts.md#work-that-must-not-overlap) |
| No cancellation after a step that cannot be undone | [`context.DisallowCancelAsync`](../contracts.md#when-it-is-too-late-to-cancel). The page hides its button by `state.can.cancel` |
| Let another user watch, cancel or answer | `Watch`, `Cancel` and `Input` with a rule |
| Tell others on the record that a job runs | [`ShownOn`](#show-a-running-job-to-others) |
| Read older jobs after changing the input type | A higher version and [`FromVersion`](../contracts.md#versions-of-a-job) |

## Retry or submit again

| Staff action | When to use it | What carries over |
| --- | --- | --- |
| **Retry failed job** | You fixed the cause of a [retryable failure](operations.md#intervene-in-a-job) | Same job ID, input and saved steps |
| **Resubmit as new job** | You can safely repeat all the work, such as rebuilding a report | Same input and contact, new ID and step keys. Previous answers stay with the original job |

Add `.Resubmittable()` before `.Handle(...)` to offer the second action to staff.
Only a signed-in contact's successful or failed job qualifies. Its site, input version and target row must still
match the registration. Portaqor validates the input and checks the contact's current access before queuing and
again at execution. Public jobs and jobs with files cannot opt in. The original and replacement have separate
references and link to each other. Once a replacement exists, staff cannot retry or resubmit the original.

During an [upgrade](upgrade.md), route staff to updated hosts before retrying jobs. Wait until all instances
have been replaced before resubmitting. On rollback, leave the upgraded schema in place. It prevents an older
host from requeuing an original that already has a replacement.

## Jobs of visitors

A signed-out visitor needs the [job key](../contracts.md#http-api) to open the job. By default the key expires
one day after the job ends. Keep it out of URLs and logs.

When a visitor or signed-in contact starts a public job, Portaqor checks the public rule only once.
The contact must stay active. On these jobs, `context.List` returns no rows and raises no error.
Use `OnRecord` or filter every row yourself if you use `context.AsApplication`, which bypasses the
contact's permissions. When a system or schedule starts the same job, the worker checks its rule
before every attempt and while the job runs.

Use a new job name when adding or removing `Public`. Keep the old registration until those jobs
finish and their results are no longer needed. Updated workers and APIs reject a visitor's job if
the registration no longer accepts visitors. For contact jobs they compare the saved `Public`
setting with the current one. Older contact jobs have no saved setting and use the current registration.

## Limits

| Limit | Default |
| --- | --- |
| Jobs at once on an instance | 8 |
| Running jobs of one contact | 2 |
| Unfinished jobs of one contact | 20 |
| Attempts | 5 |
| Time of one attempt | 1 hour |

Adjust these limits in the [`Workers` settings](../contracts.md#workers-live-updates-and-files) and the job registration. An
outage of Dataverse or another system does not use up attempts. Staff manage jobs on the
[staff page](operations.md#the-staff-page).
