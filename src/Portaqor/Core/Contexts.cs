using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;

namespace Portaqor;

/// <summary>
/// What every handler receives. Members are virtual and constructors protected only so that tests can replace them.
/// </summary>
/// <remarks>
/// What an operation starts or sends through <see cref="Jobs"/>, <see cref="Live"/>, <see cref="State"/> and
/// <see cref="Webhooks"/> is saved together with its result, and not at all when it fails. In a job the same is true for each
/// step. Outside a step it is saved at once, and again when the handler runs again.
/// </remarks>
public abstract class PortaqorContext
{
    private readonly CallState? _call;

    /// <summary>For Portaqor and for tests.</summary>
    protected internal PortaqorContext() { }

    private protected PortaqorContext(CallState call) => _call = call;

    /// <summary>
    /// The state behind the context. Every member goes through it, so a job that waits or lost its access gets the same exception
    /// from all of them.
    /// </summary>
    internal CallState Call
    {
        get
        {
            var call = _call ?? throw new NotSupportedException("A test must override this member.");
            call.Gate.ThrowIfClosed();
            return call;
        }
    }

    /// <summary>For the one answer that a handler needs after its context was closed: why.</summary>
    private protected CallState ClosedCall => _call ?? throw new NotSupportedException("A test must override this member.");

    /// <summary>Who caused this work. Verified, except that a public visitor is unknown.</summary>
    public virtual Originator Originator => Call.Originator;

    /// <summary>The site of the call. For work started by a system or schedule, the first of <see cref="Sites"/>.</summary>
    public virtual SiteInfo Site => Call.Site.Info;

    /// <summary>
    /// The sites that <see cref="Live"/> and <see cref="State"/> reach: the site of the call, or all sites of the calling system
    /// or schedule.
    /// </summary>
    public virtual IReadOnlyList<SiteInfo> Sites => Call.SiteInfos;

    /// <summary>The rule and roles that allowed this.</summary>
    public virtual AuthorizationInfo Authorization => Call.Authorization;

    /// <summary>The reference number shown on the page and in every log line, such as <c>7KQ2-M4XD</c>.</summary>
    public virtual string Reference => Call.Reference;

    /// <summary>
    /// Declared fields the page sent, such as its address or language. <b>Not trusted</b>. A job sees those of the call that
    /// started it.
    /// </summary>
    public virtual IReadOnlyDictionary<string, string> Information => Call.Information;

    /// <summary>A logger that adds site, originator, operation, job and reference to every line.</summary>
    public virtual ILogger Logger => Call.Logger;

    /// <summary>Starts, answers and cancels jobs.</summary>
    public virtual IJobs Jobs => Call.Jobs;

    /// <summary>Tells pages about changes.</summary>
    public virtual ILive Live => Call.Live;

    /// <summary>Temporary state shared between pages.</summary>
    public virtual ISharedState State => Call.State;

    /// <summary>Names of contacts, with the columns that <see cref="PortaqorBuilder.ContactCards(string[])"/> registers.</summary>
    public virtual IContacts Contacts => Call.Contacts;

    /// <summary>Clears cached permissions early, for example when a webhook reports a changed role.</summary>
    public virtual IAccessCache Access => Call.Access;

    /// <summary>Sends webhooks to other systems.</summary>
    public virtual IWebhooks Webhooks => Call.Webhooks;

    /// <summary>
    /// A client for a registered outside service, with its address, sign-in, timeouts, retries and limits. Use relative
    /// addresses. Do not dispose it.
    /// </summary>
    public virtual HttpClient Service(string name) => Call.CreateClient(name);

    /// <summary>
    /// Dataverse with all rights of Portaqor's application user and <b>without any permission check</b>. Every use is logged
    /// with the reason.
    /// </summary>
    public virtual IDataverse AsApplication(string reason) => Call.AsApplication(reason);

    /// <summary>Adds a line to the audit record of this work. Do not include names or other personal data.</summary>
    public virtual void AddAuditNote(string text) => Call.AddAuditNote(text);
}

/// <summary>Context of an operation without a record.</summary>
public class OperationContext : PortaqorContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal OperationContext() { }

    /// <summary>
    /// Omits this result from storage even if the registration keeps results. The first caller still receives it.
    /// A duplicate write receives the usual success acknowledgement without the result.
    /// </summary>
    public virtual void DiscardResult() => Call.OmitResult = true;

    internal OperationContext(CallState call) : base(call) { }

    /// <summary>
    /// The file sent with the call. Its content can be read once. Throws when the operation does not declare
    /// <c>AcceptsFile</c>.
    /// </summary>
    public virtual IncomingFile File => Call.File;
}

/// <summary>Context of an operation on one checked row.</summary>
public class RecordContext : OperationContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal RecordContext() { }

    internal RecordContext(CallState call) : base(call) { }

    /// <summary>The checked row.</summary>
    public virtual IRecord Record => Call.Record;
}

/// <summary>Context of an operation that lists rows.</summary>
public class ListContext : OperationContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal ListContext() { }

    internal ListContext(CallState call) : base(call) { }

    /// <summary>The rows the originator may read.</summary>
    public virtual IRecordList List => Call.List;
}

/// <summary>Context of an operation that creates rows.</summary>
public class CreateContext : OperationContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal CreateContext() { }

    internal CreateContext(CallState call) : base(call) { }

    /// <summary>Creates rows the originator may create.</summary>
    public virtual INewRecords NewRecords => Call.NewRecords;
}

/// <summary>Context of work that runs as a job: jobs, incoming events and catch-up.</summary>
public class WorkContext : PortaqorContext
{
    private static readonly Backoff ConfirmEvery = Backoff.From(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

    /// <summary>For Portaqor and for tests.</summary>
    protected internal WorkContext() { }

    internal WorkContext(CallState call) : base(call) { }

    /// <summary>ID of the job.</summary>
    public virtual Guid JobId => Call.Run.JobId;

    /// <summary>Number of this attempt, starting with 1.</summary>
    public virtual int Attempt => Call.Run.Attempt;

    /// <summary>
    /// When the job was started, by the clock of PostgreSQL. It stays the same in every attempt and after a wait, so it can be a limit such as "rows
    /// changed before the start". For an event it is the time of its arrival.
    /// </summary>
    public virtual DateTimeOffset CreatedAt => Call.Run.CreatedAt;

    /// <summary>
    /// Why the cancellation token of the handler ended. Undo prepared work only after <see cref="JobStop.Cancelled"/>: after
    /// <see cref="JobStop.GoesOn"/> the job runs again. Clean-up that must not be missed belongs in <c>OnEnded</c>.
    /// </summary>
    public virtual JobStop StopReason => ClosedCall.Run.Stop;

    /// <summary>
    /// An ID for a new row that is the same in every attempt of this job and different in every other job. Create the row with it, so that a step that is
    /// interrupted after its effect finds the row instead of creating a second one.
    /// </summary>
    /// <param name="name">Unique for each row within the job. Include a number in a loop. It can be the name of a step.</param>
    public virtual Guid StepId(string name) => Call.Run.StepId(name);

    /// <summary>
    /// Runs a named step once and saves its result. When the handler runs again, after an error, a restart or a wait, it starts
    /// from the top, and a finished step returns its saved result without running.
    /// </summary>
    /// <param name="name">Unique within the job. Include a number in a loop.</param>
    /// <param name="run">The code. Its result is stored as JSON, up to 64 KB, so return IDs and counts, not file contents.</param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task<TValue> StepAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken) =>
        Call.Run.StepAsync(name, run, cancellationToken);

    /// <inheritdoc cref="StepAsync{TValue}"/>
    public virtual Task StepAsync(
        string name, Func<StepContext, CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        return StepAsync(
            name,
            async (step, stepCancellation) =>
            {
                await run(step, stepCancellation);
                return None.Value;
            },
            cancellationToken);
    }

    /// <summary>
    /// A step that starts work in a system which cannot recognize a repeated request. The start is stored before the code runs, so no later attempt
    /// starts the work again: it only asks whether the work is there.
    /// </summary>
    /// <remarks>
    /// When <paramref name="confirm"/> finds the work, its answer is the result of the step. When it does not, the job fails with the code
    /// <c>outcome_unknown</c> and without another attempt. The code may start again only after a failure before anything was sent: Portaqor knows it for
    /// <c>context.Service</c> and Dataverse, and your code says it with <see cref="PortaqorException.NothingHappened"/>. So do one thing in
    /// <paramref name="start"/>. Like a wait, it can give the worker back and let the handler run again from the top.
    /// </remarks>
    /// <param name="name">Unique within the job. Include a number in a loop.</param>
    /// <param name="start">Starts the work once. Its result is stored as JSON, up to 64 KB.</param>
    /// <param name="confirm">Looks for the work, for example by an order number. Null: not found. It changes nothing.</param>
    /// <param name="confirmFor">How long to look for the work, starting at the first confirmation attempt. The deadline survives retries and restarts. At least one probe runs.</param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<TValue?>> confirm,
        TimeSpan confirmFor, CancellationToken cancellationToken) where TValue : class =>
        StartOnceAsync(name, start, confirm, ConfirmEvery, confirmFor, cancellationToken);

    /// <summary>Starts work at most once and checks for its result with the given pauses if the outcome is uncertain.</summary>
    public virtual Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<TValue?>> confirm,
        Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(every);
        return Call.Run.StartOnceAsync(name, start, async (step, stop) => await confirm(step, stop) is { } found ? (true, found) : default, every, confirmFor, cancellationToken);
    }

    /// <inheritdoc cref="StartOnceAsync{TValue}(string, Func{StepContext, CancellationToken, Task{TValue}}, Func{StepContext, CancellationToken, Task{TValue}}, TimeSpan, CancellationToken)"/>
    public virtual Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<TValue?>> confirm,
        TimeSpan confirmFor, CancellationToken cancellationToken) where TValue : struct =>
        StartOnceAsync(name, start, confirm, ConfirmEvery, confirmFor, cancellationToken);

    /// <summary>Starts work at most once and checks for its result with the given pauses if the outcome is uncertain.</summary>
    public virtual Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<TValue?>> confirm,
        Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken) where TValue : struct
    {
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(every);
        return Call.Run.StartOnceAsync(name, start, async (step, stop) => await confirm(step, stop) is { } found ? (true, found) : default, every, confirmFor, cancellationToken);
    }
}

/// <summary>Information about one step.</summary>
/// <param name="IdempotencyKey">
/// The same in every attempt. Send it to other systems, or store it in a key column, because a step can be interrupted after
/// its effect and then runs again.
/// </param>
public sealed record StepContext(string IdempotencyKey);

/// <summary>The occurrence that started the job, unchanged on every retry.</summary>
/// <param name="DueAt">The cron occurrence in UTC. Null when staff chose Run now.</param>
/// <param name="Skipped">Earlier occurrences left out when this run was started.</param>
public sealed record ScheduleRun(DateTimeOffset? DueAt, int Skipped)
{
    /// <summary>True when staff chose Run now.</summary>
    public bool IsManual => DueAt is null;
}

/// <summary>Context of a job without a record.</summary>
public class JobContext : WorkContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal JobContext() { }

    internal JobContext(CallState call) : base(call) { }

    /// <summary>The schedule run for jobs started directly by a schedule. Null for other jobs or jobs stored by older versions.</summary>
    public virtual ScheduleRun? Schedule => Call.Start.Schedule;

    /// <summary>
    /// The temporary file of the job. Throws when the job does not declare <c>AcceptsFile</c>, and after <see cref="ReleaseFileAsync"/>.
    /// </summary>
    public virtual IncomingFile File => Call.File;

    /// <summary>
    /// From now on nobody can cancel the job. Call it directly before work that cannot be undone, such as the step that sends an order. A page then gets
    /// <c>can.cancel: false</c>, a later cancellation is a <see cref="ErrorCode.Conflict"/> with the reason <c>too_late</c>, and the job goes on to its own
    /// end, also after a shutdown or a lost worker.
    /// </summary>
    /// <remarks>
    /// It counts at once, also in a step, and for all later attempts. When somebody has cancelled the job before, it throws an
    /// <see cref="OperationCanceledException"/> and the job ends as cancelled. A second call does nothing.
    /// </remarks>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task DisallowCancelAsync(CancellationToken cancellationToken) => Call.Run.DisallowCancelAsync(cancellationToken);

    /// <summary>
    /// Gives the file up when the job has finished with it, for example after a step has copied it. The content is deleted within seconds. The job
    /// can then wait longer than files are kept, and later attempts run without the file.
    /// </summary>
    /// <remarks>
    /// Call it at the end of the step that uses the file: both are then stored together, and an interrupted step still has its file. Outside a step it
    /// counts at once. Later attempts skip the finished step, so read <see cref="File"/> only in it. A second call does nothing.
    /// </remarks>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task ReleaseFileAsync(CancellationToken cancellationToken) => Call.Run.ReleaseFileAsync(cancellationToken);

    /// <summary>Saves progress and shows it to pages, at most once a second. Values in between are skipped.</summary>
    public virtual Task ReportAsync(JobProgress progress, CancellationToken cancellationToken) => Call.Run.ReportAsync(progress, cancellationToken);

    /// <summary>
    /// Waits for a declared input. The worker is released, so nothing after this line runs now: the handler starts again from
    /// the top when the input arrives. Work before it belongs in steps.
    /// </summary>
    /// <remarks>
    /// An exclusive job keeps its key during the wait unless its registration calls <c>ReleaseLockWhileWaiting</c> for this input.
    /// Input sent before the job waits is kept. Each input counts once: a second wait for the same name takes the second input.
    /// Waits for the same name are told apart by their order, so call them in the same order in every attempt, or give each one a key.
    /// Portaqor stops the handler with an exception. Code that catches it changes nothing, because its result is ignored.
    /// </remarks>
    /// <param name="input">Name of the input.</param>
    /// <param name="deadline">
    /// Time from the first wait. After it the job fails. A job with a file cannot wait longer than the file is kept, 24 hours by
    /// default.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task<JobInput<TValue>> WaitForAsync<TValue>(
        string input, TimeSpan deadline, CancellationToken cancellationToken) where TValue : class => Call.Run.WaitForAsync<TValue>(input, deadline, null, cancellationToken);

    /// <summary>
    /// As <see cref="WaitForAsync{TValue}(string, TimeSpan, CancellationToken)"/>, for a job that does not come to its waits in the same order
    /// in every attempt, for example because it skips a phase that is done.
    /// </summary>
    /// <param name="input">Name of the input.</param>
    /// <param name="deadline">Time from the first wait. After it the job fails.</param>
    /// <param name="key">
    /// Names this wait, for example <c>phase-2</c>. The same key gives the same answer in every attempt, whatever was waited for before it.
    /// Use another key for each wait, with a number in a loop. At most 200 characters.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task<JobInput<TValue>> WaitForAsync<TValue>(
        string input, TimeSpan deadline, string key, CancellationToken cancellationToken) where TValue : class => Call.Run.WaitForAsync<TValue>(input, deadline, Key(key), cancellationToken);

    /// <summary>
    /// As <see cref="WaitForAsync{TValue}(string, TimeSpan, CancellationToken)"/>, but the job goes on after the deadline: the handler starts again from the top, and this returns null. It
    /// stays null in every later attempt.
    /// </summary>
    /// <remarks>
    /// Input that comes after the deadline is kept for the next wait for the same name, so a loop can send a reminder and wait again.
    /// </remarks>
    /// <param name="input">Name of the input.</param>
    /// <param name="deadline">
    /// Time from the first wait. A job with a file cannot wait longer than the file is kept, 24 hours by default.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    /// <returns>The input, or null when none came in time.</returns>
    public virtual Task<JobInput<TValue>?> TryWaitForAsync<TValue>(
        string input, TimeSpan deadline, CancellationToken cancellationToken) where TValue : class => Call.Run.TryWaitForAsync<TValue>(input, deadline, null, cancellationToken);

    /// <summary>As <see cref="TryWaitForAsync{TValue}(string, TimeSpan, CancellationToken)"/>, for waits in another order in another attempt.</summary>
    /// <param name="input">Name of the input.</param>
    /// <param name="deadline">Time from the first wait.</param>
    /// <param name="key">
    /// Names this wait, for example <c>phase-2</c>. The same key gives the same answer in every attempt, whatever was waited for before it.
    /// Use another key for each wait, with a number in a loop. At most 200 characters.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    /// <returns>The input, or null when none came in time.</returns>
    public virtual Task<JobInput<TValue>?> TryWaitForAsync<TValue>(
        string input, TimeSpan deadline, string key, CancellationToken cancellationToken) where TValue : class => Call.Run.TryWaitForAsync<TValue>(input, deadline, Key(key), cancellationToken);

    /// <summary>
    /// Schedule a longer pause outside <c>StepAsync</c> only. Each pause ends the attempt, adds timeline rows and releases the worker.
    /// The next attempt starts the handler from the top. Put earlier work in steps. Allow about five seconds as a practical minimum,
    /// even for a shorter delay. Use <c>PollAsync</c> to check status in another system.
    /// </summary>
    /// <remarks>
    /// Delays are told apart by their order, so call them in the same order in every attempt, or give each one a key. Portaqor stops the
    /// handler with an exception. Code that catches it changes nothing, because its result is ignored.
    /// </remarks>
    /// <param name="delay">
    /// Time from the first attempt that comes here. The job continues when a worker is free then. A job with a file cannot wait longer than the
    /// file is kept, 24 hours by default.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Call.Run.DelayAsync(delay, null, cancellationToken);

    /// <summary>
    /// As <see cref="DelayAsync(TimeSpan, CancellationToken)"/>, with a key. Call outside <c>StepAsync</c> only.
    /// Each pause ends the attempt and adds timeline rows. The next attempt starts from the top. Allow about five seconds
    /// as a practical minimum. Use <c>PollAsync</c> to check status in another system.
    /// </summary>
    /// <param name="delay">Time from the first attempt that comes here.</param>
    /// <param name="key">
    /// Names this delay, for example <c>phase-2</c>. The same key is the same delay in every attempt, whatever came before it.
    /// Use another key for each delay, with a number in a loop. At most 200 characters.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    public virtual Task DelayAsync(TimeSpan delay, string key, CancellationToken cancellationToken) => Call.Run.DelayAsync(delay, Key(key), cancellationToken);

    /// <summary>
    /// Asks another system again and again until it answers or the time is over. A long pause gives the worker back, and the handler starts again from
    /// the top after it, so work before it belongs in steps.
    /// </summary>
    /// <remarks>
    /// The answer is stored like the result of a step, and so is "no answer". A question that ends with <see cref="ErrorCode.Unavailable"/> counts as no
    /// answer yet. Any other exception ends the attempt as usual, and the next one goes on asking.
    /// </remarks>
    /// <param name="name">Unique within the job. Include a number in a loop.</param>
    /// <param name="probe">Asks once. Null: no answer yet. It changes nothing.</param>
    /// <param name="every">The pauses, for example <c>Backoff.From(TimeSpan.FromSeconds(1), max: TimeSpan.FromMinutes(1))</c>.</param>
    /// <param name="deadline">
    /// Time from the first question, also over restarts. The last question comes at its end. A job with a file cannot ask longer than the file is kept,
    /// 24 hours by default.
    /// </param>
    /// <param name="cancellationToken">Ends with the attempt.</param>
    /// <returns>The answer, or null when none came in time.</returns>
    public virtual Task<TValue?> PollAsync<TValue>(
        string name, Func<CancellationToken, Task<TValue?>> probe, Backoff every, TimeSpan deadline, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentNullException.ThrowIfNull(probe);
        return Call.Run.PollAsync<TValue?>(name, async stop => await probe(stop) is { } found ? (true, found) : default, every, deadline, null, cancellationToken);
    }

    /// <inheritdoc cref="PollAsync{TValue}(string, Func{CancellationToken, Task{TValue}}, Backoff, TimeSpan, CancellationToken)"/>
    public virtual Task<TValue?> PollAsync<TValue>(
        string name, Func<CancellationToken, Task<TValue?>> probe, Backoff every, TimeSpan deadline, CancellationToken cancellationToken) where TValue : struct
    {
        ArgumentNullException.ThrowIfNull(probe);
        return Call.Run.PollAsync<TValue?>(name, async stop => await probe(stop) is { } found ? (true, found) : default, every, deadline, null, cancellationToken);
    }

    /// <summary>A forgotten key must not turn into a wait by order.</summary>
    private static string Key(string key) => key ?? throw new ArgumentNullException(nameof(key));

    /// <summary>
    /// Ends the job as <c>partly_succeeded</c> when the handler returns. The page sees the failures beside the result. An empty
    /// list changes nothing.
    /// </summary>
    public virtual void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures) => Call.Run.PartlySucceeded(failures);
}

/// <summary>Context of a job on one checked row.</summary>
public class RecordJobContext : JobContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal RecordJobContext() { }

    internal RecordJobContext(CallState call) : base(call) { }

    /// <summary>The checked row. Access is checked again while the job runs.</summary>
    public virtual IRecord Record => Call.Record;
}

/// <summary>Context of a job that reads a list.</summary>
public class ListJobContext : JobContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal ListJobContext() { }

    internal ListJobContext(CallState call) : base(call) { }

    /// <summary>The rows the originator may read.</summary>
    public virtual IRecordList List => Call.List;
}

/// <summary>Context of a job that creates rows.</summary>
public class CreateJobContext : JobContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal CreateJobContext() { }

    internal CreateJobContext(CallState call) : base(call) { }

    /// <summary>Creates rows the originator may create.</summary>
    public virtual INewRecords NewRecords => Call.NewRecords;
}

/// <summary>Context of an incoming event. <see cref="PortaqorContext.Originator"/> is the calling system.</summary>
public class EventContext : WorkContext
{
    /// <summary>For Portaqor and for tests.</summary>
    protected internal EventContext() { }

    internal EventContext(CallState call) : base(call) { }

    /// <summary>ID of the event, the same when it is delivered again.</summary>
    public virtual string EventId => Call.EventId;
}

/// <summary>Who caused the work.</summary>
/// <param name="Kind">Kind of originator.</param>
/// <param name="ContactId">The contact, only for <see cref="OriginatorKind.Contact"/>.</param>
/// <param name="Name">Registered name of the system or schedule. Null for contacts and visitors.</param>
public sealed record Originator(OriginatorKind Kind, Guid? ContactId = null, string? Name = null);

/// <summary>Kinds of originator.</summary>
public enum OriginatorKind
{
    /// <summary>A signed-in portal contact.</summary>
    Contact,

    /// <summary>A public visitor. Nothing is known about the person.</summary>
    Visitor,

    /// <summary>A registered calling system.</summary>
    System,

    /// <summary>A schedule.</summary>
    Schedule,
}

/// <summary>A portal.</summary>
/// <param name="Name">Name in the configuration.</param>
/// <param name="Environment">Name of its Dataverse environment.</param>
/// <param name="WebsiteId">ID of the website record.</param>
public sealed record SiteInfo(string Name, string Environment, Guid WebsiteId);

/// <summary>Why the work was allowed.</summary>
/// <param name="Rule">The rule as text.</param>
/// <param name="Roles">Unambiguous active web role names of the contact on this site. Empty for others.</param>
public sealed record AuthorizationInfo(string Rule, IReadOnlyList<string> Roles);

/// <summary>Progress of a job, as the page receives it.</summary>
/// <param name="Percent">0 to 100.</param>
/// <param name="Step">Text for the user.</param>
/// <param name="Data">Consumer data, sent as JSON, up to 4 KB. Live updates carry it up to 1 KB. Beyond that a page reads the state of the job to get it.</param>
public sealed record JobProgress(int Percent, string? Step = null, object? Data = null);

/// <summary>An input that a job received.</summary>
/// <param name="Value">The validated input.</param>
/// <param name="From">Who sent it, which can be somebody else than the originator of the job.</param>
public sealed record JobInput<TValue>(TValue Value, Originator From) where TValue : class;

/// <summary>One failed item among several. The page can see it.</summary>
/// <param name="Index">Position in the list or file, starting with 0.</param>
/// <param name="Reason">
/// A text by the consumer. When Portaqor reports it, an error code: <c>denied</c>, <c>invalid</c>, <c>failed</c>, or <c>conflict</c> when a row
/// with the same key exists already. Details are only in the logs.
/// </param>
public sealed record ItemFailure(int Index, string Reason)
{
    /// <summary>The ID or another name of the item, when its position says nothing to the page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }
}
