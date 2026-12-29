using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Definitions;

namespace Portaqor;

/// <summary>What operations, jobs and files have in common. The methods can be called in any order.</summary>
public abstract class RuleBuilder<TSelf> where TSelf : RuleBuilder<TSelf>
{
    private protected RuleBuilder(CallDraft draft) => Draft = draft;

    internal CallDraft Draft { get; }

    private protected TSelf Self => (TSelf)this;

    /// <summary>
    /// Tightens the limits for handler notes on this registration. The host limits still apply. Use zero notes to keep only the audit record.
    /// </summary>
    public TSelf LimitAuditNotes(int maxNotes, int maxCharacters = 500)
    {
        Draft.Once(nameof(LimitAuditNotes)).NoteLimits = new AuditLimits(maxNotes, maxCharacters);
        return Self;
    }

    /// <summary>Limit failure information returned to pages. The default is <see cref="Portaqor.FailureDisclosure.Full"/>.</summary>
    public TSelf FailureDisclosure(FailureDisclosure value)
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        Draft.Once(nameof(FailureDisclosure)).FailureDisclosure = value;
        return Self;
    }

    /// <summary>Require a scanner, shorten upload checks or replace their refusal text for this registration.</summary>
    public TSelf InspectFiles(FileInspection inspection)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        Draft.Once(nameof(InspectFiles)).Inspection = inspection;
        return Self;
    }

    /// <summary>Required. Who may do this. For a job: who may start it.</summary>
    public TSelf Allow(Rule rule)
    {
        Draft.Once(nameof(Allow)).SetRule(rule);
        return Self;
    }

    /// <summary>Limits this to the named sites. Without it, it exists on every site.</summary>
    public TSelf OnSites(params string[] sites)
    {
        Draft.Once(nameof(OnSites)).Sites = sites;
        return Self;
    }

    /// <summary>
    /// How old cached roles, permissions and scopes may be. Default: the configured value, 60 seconds. Zero asks every time.
    /// </summary>
    public TSelf MaxDecisionAge(TimeSpan age)
    {
        Draft.Once(nameof(MaxDecisionAge)).MaxDecisionAge = age;
        return Self;
    }

    /// <summary>
    /// Tighten the age of successful record checks without refreshing roles or permissions more often.
    /// Zero disables sharing. The host limit and <c>MaxDecisionAge</c> still apply.
    /// </summary>
    public TSelf MaxRecordAge(TimeSpan age)
    {
        Draft.Once(nameof(MaxRecordAge)).MaxRecordAge = age;
        return Self;
    }

    /// <summary>
    /// Limits for signed-in callers. Defaults: 1024 KB without a file, and 60 calls a minute for each contact and instance. A
    /// public registration uses <see cref="PublicLimits"/> instead.
    /// </summary>
    public TSelf Limits(int? bodyKb = null, int? perMinute = null)
    {
        Draft.Once(nameof(Limits)).BodyKb = bodyKb;
        Draft.PerMinute = perMinute;
        return Self;
    }

    /// <summary>How long the handler may run. Default: 30 seconds for an operation, one hour for each attempt of a job.</summary>
    public TSelf TimeLimit(TimeSpan limit)
    {
        Draft.Once(nameof(TimeLimit)).TimeLimit = limit;
        return Self;
    }

    /// <summary>
    /// Saves the intention before the work and the result after it. If the intention cannot be saved, nothing runs. Without this,
    /// everything that is not read-only is audited together with its result.
    /// </summary>
    public TSelf RequireAudit()
    {
        Draft.AuditRequired = true;
        return Self;
    }
}

/// <summary>What operations and jobs have in common. The methods can be called in any order.</summary>
public abstract class CallBuilder<TSelf, TInput> : RuleBuilder<TSelf> where TSelf : CallBuilder<TSelf, TInput>
{
    private protected CallBuilder(CallDraft draft) : base(draft) { }

    /// <summary>
    /// Columns of the table that the handler may read, filter and sort by. The contact then also needs the Read privilege.
    /// </summary>
    public TSelf Reads(params string[] columns)
    {
        Draft.Reads.AddRange(columns);
        return Self;
    }

    /// <summary>
    /// Further privileges on the row that the caller must have, although the handler does not use them. For example a read-only operation that lists the
    /// current editors only to somebody who may change the record: <c>RequiresAlso(Privilege.Write)</c>. On a list only rows with all of these
    /// privileges are found. The handler gets no right from it: it can still do only what the first step names.
    /// </summary>
    /// <param name="privileges">Any except <see cref="Privilege.Create"/>. Only after <c>OnRecord</c> and <c>OnList</c>.</param>
    public TSelf RequiresAlso(Privilege privileges)
    {
        Draft.Once(nameof(RequiresAlso)).Also = privileges;
        return Self;
    }

    /// <summary>
    /// Columns of a table that the handler's queries join. Only the main table is filtered by permissions, so this shows data
    /// of rows that the contact may not be able to read on their own.
    /// </summary>
    public TSelf ReadsFrom(string joinedTable, params string[] columns)
    {
        Draft.ReadsFrom.AddRange(columns.Select(column => (joinedTable, column)));
        return Self;
    }

    /// <summary>Columns the handler may write. A lookup is declared with <see cref="Lookup"/> instead.</summary>
    public TSelf Writes(params string[] columns)
    {
        Draft.Writes.AddRange(columns);
        return Self;
    }

    /// <summary>
    /// A lookup column the handler may write. It needs Append To on the changed row and Append on the row it links to, also for
    /// the row it linked to before. For a lookup to several tables, call this once for each table.
    /// </summary>
    /// <param name="column">Logical name of the lookup column.</param>
    /// <param name="table">Table it links to.</param>
    /// <param name="id">
    /// Field of the input that holds the row. It is checked before the handler runs, and the handler can then write only this
    /// row or null. Without it, each row is checked when the handler writes it.
    /// </param>
    /// <param name="rule">Rule for the linked row. Default: the rule of the operation.</param>
    public TSelf Lookup(string column, string table, Func<TInput, Guid?>? id = null, Rule? rule = null)
    {
        Draft.Lookups.Add(Link(column, table, id, rule));
        return Self;
    }

    /// <summary>
    /// A relationship through which the handler may link and unlink the record. Same privileges and parameters as
    /// <see cref="Lookup"/>.
    /// </summary>
    public TSelf Links(string relationship, string table, Func<TInput, Guid?>? id = null, Rule? rule = null)
    {
        Draft.Links.Add(Link(relationship, table, id, rule));
        return Self;
    }

    /// <summary>
    /// Confirms that declared columns may be written although a permission or an access path uses them. Without it, startup
    /// fails.
    /// </summary>
    public TSelf ChangesAccess(params string[] columns)
    {
        Draft.ChangesAccess.AddRange(columns);
        return Self;
    }

    /// <summary>Confirms that deleting the record may delete its child rows. Without it, such a delete is refused.</summary>
    public TSelf DeletesChildRows()
    {
        Draft.DeletesChildRows = true;
        return Self;
    }

    /// <summary>Opens this to visitors who are not signed in. The rule then decides without a contact.</summary>
    /// <param name="limits">All limits.</param>
    /// <param name="reference">Field of the input that identifies the record, so that guessing is limited for each value.</param>
    public TSelf Public(PublicLimits limits, Func<TInput, string> reference)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(reference);
        Draft.Once(nameof(Public)).PublicLimits = limits;
        Draft.Reference = input => reference((TInput)input);
        return Self;
    }

    /// <summary>Asks a CAPTCHA provider before the rule. Only for public registrations.</summary>
    /// <param name="answer">Field of the input that holds the provider's answer. An empty one is refused.</param>
    public TSelf BotCheck<TCheck>(Func<TInput, string?> answer) where TCheck : class, IBotCheck
    {
        ArgumentNullException.ThrowIfNull(answer);
        Draft.Owner.Services.TryAddTransient<TCheck>();
        Draft.Once(nameof(BotCheck)).BotCheck = new BotCheckRule(
            typeof(TCheck), static services => services.GetRequiredService<TCheck>(), input => answer((TInput)input));
        return Self;
    }

    /// <summary>
    /// Requires one file with the call, sent as multipart: first the field <c>input</c> with the JSON, then the field
    /// <c>file</c>. A job's file is stored temporarily and deleted when the job ends.
    /// </summary>
    /// <param name="maxMb">Largest file.</param>
    /// <param name="extensions">Accepted types, such as <c>.xlsx</c>. The first bytes must match.</param>
    public TSelf AcceptsFile(int maxMb, params string[] extensions)
    {
        Draft.Once(nameof(AcceptsFile)).File = (maxMb, extensions);
        return Self;
    }

    /// <summary>
    /// Checks the file of this registration only, after the <see cref="IFileScanner"/> of the host. A file with a problem is refused with
    /// 400 before the handler runs or the job exists. The file waits in temporary storage during the check.
    /// </summary>
    public TSelf ChecksFile<TCheck>() where TCheck : class, IFileCheck
    {
        Draft.Owner.Services.TryAddTransient<TCheck>();
        Draft.Once(nameof(ChecksFile)).FileCheck = new FileCheckRule(typeof(TCheck), static services => services.GetRequiredService<TCheck>());
        return Self;
    }

    /// <summary>Fields of the input that may appear in detailed logs. Without it, no field is logged.</summary>
    public TSelf Logs(Func<TInput, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Draft.Once(nameof(Logs)).Logs = input => fields((TInput)input);
        return Self;
    }

    /// <summary>
    /// Refuses the call as <see cref="ErrorCode.Conflict"/> when the record changed since the page read it. Only for a record that
    /// the page names.
    /// </summary>
    /// <param name="version">
    /// Field of the input that holds the <see cref="IRecord.Version"/> the page received. Null or empty checks nothing.
    /// </param>
    public TSelf ExpectsVersion(Func<TInput, string?> version)
    {
        ArgumentNullException.ThrowIfNull(version);
        Draft.Once(nameof(ExpectsVersion)).ExpectsVersion = input => version((TInput)input);
        return Self;
    }

    /// <summary>
    /// Works alone: of all operations and jobs with the same <paramref name="name"/> only one at a time has a key, over all instances and all sites of the
    /// environment. <c>.Exclusive("order", input => input.OrderId)</c> on each of them keeps them apart. By default a job keeps the key through
    /// input waits, retries and cleanup with <c>OnEnded</c>. See <c>ReleaseLockWhileWaiting</c> and <c>ReleaseLockBeforeEndHandler</c>. Refused work gets <see cref="ErrorCode.Conflict"/> with the reason <c>busy</c>.
    /// </summary>
    /// <param name="name">What the key belongs to, such as <c>order</c>.</param>
    /// <param name="key">
    /// At most 200 characters, compared exactly. Null or empty takes no lock. Only a hash of it is stored. It must depend on the input alone.
    /// </param>
    /// <param name="whenBusy">What happens while other work has the key.</param>
    public TSelf Exclusive(string name, Func<TInput, string?> key, WhenBusy whenBusy = WhenBusy.Refuse)
    {
        ArgumentNullException.ThrowIfNull(key);
        Draft.Once(nameof(Exclusive)).Exclusive = new ExclusiveRule(name, input => key((TInput)input), whenBusy);
        return Self;
    }

    /// <inheritdoc cref="Exclusive(string,Func{TInput,string},WhenBusy)"/>
    public TSelf Exclusive(string name, Func<TInput, Guid> key, WhenBusy whenBusy = WhenBusy.Refuse)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Exclusive(name, input => key(input).ToString("D"), whenBusy);
    }

    private LinkDraft Link(string name, string table, Func<TInput, Guid?>? id, Rule? rule) =>
        new(name, table, id is null ? null : input => id((TInput)input), rule is null ? null : Draft.Owner.Use(rule));
}

/// <summary>First step of an operation: says which row it is about.</summary>
public sealed class OperationStart<TInput, TResult> where TInput : class
{
    private readonly CallDraft _draft;

    internal OperationStart(CallDraft draft) => _draft = draft;

    /// <summary>About one row that the page names.</summary>
    /// <param name="table">Logical name of the table.</param>
    /// <param name="id">Field of the input that holds the row's ID.</param>
    /// <param name="privilege">What the handler does with the row.</param>
    public OperationBuilder<RecordContext, TInput, TResult> OnRecord(
        string table, Func<TInput, Guid> id, Privilege privilege)
    {
        ArgumentNullException.ThrowIfNull(id);
        _draft.RecordId = input => id((TInput)input);
        return Targeting<RecordContext>(TargetKind.Record, table, privilege);
    }

    /// <summary>
    /// About one row that the rule finds, for example by number and postcode. Needs a <see cref="Rule.Custom{TEvaluator}"/> that
    /// answers with <see cref="AccessAnswer.AllowOnly"/> and one ID.
    /// </summary>
    public OperationBuilder<RecordContext, TInput, TResult> OnRecord(string table, Privilege privilege) =>
        Targeting<RecordContext>(TargetKind.FoundRecord, table, privilege);

    /// <summary>Lists rows. Portaqor adds the permission filter and the paging.</summary>
    public OperationBuilder<ListContext, TInput, TResult> OnList(string table) =>
        Targeting<ListContext>(TargetKind.List, table, Privilege.Read);

    /// <summary>Creates rows. Portaqor sets the contact or account lookup that a permission needs.</summary>
    public OperationBuilder<CreateContext, TInput, TResult> OnCreate(string table) =>
        Targeting<CreateContext>(TargetKind.Create, table, Privilege.Create);

    /// <summary>About no row that Portaqor could check.</summary>
    /// <param name="reason">Why, for reviewers and staff.</param>
    public OperationBuilder<OperationContext, TInput, TResult> WithoutRecord(string reason)
    {
        _draft.Reason = reason;
        return Targeting<OperationContext>(TargetKind.None, null, Privilege.None);
    }

    private OperationBuilder<TContext, TInput, TResult> Targeting<TContext>(TargetKind target, string? table, Privilege privilege)
        where TContext : OperationContext
    {
        _draft.Once("The first step").Target = target;
        _draft.Table = table;
        _draft.Privilege = privilege;
        return new(_draft);
    }
}

/// <summary>What a new start of a job with the same OneAtATime key can do.</summary>
public enum WhenRunning
{
    /// <summary>Return the existing job to a caller who may watch it. Ignore any new input and file.</summary>
    Reuse,

    /// <summary>Return the existing job only if its version, typed input, uploaded file name and content match.</summary>
    RefuseDifferentInput,

    /// <summary>Refuse every new start with this key until the job ends.</summary>
    Refuse,
}

/// <summary>What <c>Exclusive</c> does with work whose key is taken.</summary>
public enum WhenBusy
{
    /// <summary>It ends with <see cref="ErrorCode.Conflict"/> and the reason <c>busy</c>. Nothing has happened.</summary>
    Refuse,

    /// <summary>
    /// A job stays in the queue until the key is free. An operation waits for at most half of its time limit, then it is refused.
    /// </summary>
    Queue,
}

/// <summary>An operation. <c>Handle</c> ends the registration.</summary>
public sealed class OperationBuilder<TContext, TInput, TResult> : CallBuilder<OperationBuilder<TContext, TInput, TResult>, TInput>
    where TContext : OperationContext
    where TInput : class
{
    internal OperationBuilder(CallDraft draft) : base(draft) { }

    /// <summary>
    /// The handler changes nothing, here or in another system. The call then needs no <c>Idempotency-Key</c> and works while
    /// PostgreSQL is down.
    /// </summary>
    public OperationBuilder<TContext, TInput, TResult> ReadOnly()
    {
        Draft.ReadOnly = true;
        return this;
    }

    /// <summary>
    /// Let an operation on a named ID reuse a positive record check within its decision and record age limits,
    /// even when the caller must have Write. The handler gets the record ID and table only. It cannot change
    /// Dataverse, run messages or obtain a Dataverse token. Shared state and other effects still use a request key.
    /// </summary>
    public OperationBuilder<TContext, TInput, TResult> SharesRecordCheck()
    {
        Draft.Once(nameof(SharesRecordCheck)).SharesRecordCheck = true;
        return this;
    }

    /// <summary>
    /// Stores only that the call succeeded, not what it answered. Otherwise the answer stays in PostgreSQL for <c>Retention:RequestKeys</c>, so
    /// that a repeated call gets it again. Use this when the answer has personal data, or depends on the roles of the caller: a repeated call does
    /// nothing and gets <c>already_done</c>, and the page reads the record again.
    /// </summary>
    public OperationBuilder<TContext, TInput, TResult> DiscardResult()
    {
        Draft.Once("DiscardResult or KeepResult").DiscardsResult = true;
        return this;
    }

    /// <summary>Stores the answer for a repeated call although the host called <see cref="PortaqorBuilder.DiscardResults"/>.</summary>
    public OperationBuilder<TContext, TInput, TResult> KeepResult()
    {
        Draft.Once("DiscardResult or KeepResult").DiscardsResult = false;
        return this;
    }

    /// <summary>
    /// Keeps the response for repeated writes for at most this long after the request starts. The key itself still prevents
    /// another execution for its full retention period. Only nonempty JSON answers of at most 64 KiB can be kept.
    /// </summary>
    public OperationBuilder<TContext, TInput, TResult> KeepResultFor(TimeSpan lifetime)
    {
        Draft.ResultLifetime = lifetime;
        return KeepResult();
    }

    /// <summary>The code to run.</summary>
    public void Handle(Func<TContext, TInput, CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Draft.SetHandler(async (context, input, cancellationToken) => await handler((TContext)context, (TInput)input, cancellationToken));
    }

    /// <summary>A class to run, created by dependency injection for each call.</summary>
    public void Handle<THandler>() where THandler : class, IHandler<TContext, TInput, TResult>
    {
        Draft.Owner.Services.TryAddTransient<THandler>();
        Draft.SetHandler(static async (context, input, cancellationToken) =>
            await context.Call.Services.GetRequiredService<THandler>().HandleAsync((TContext)context, (TInput)input, cancellationToken));
    }
}

/// <summary>First step of a job: says which row it is about. Same choices as <see cref="OperationStart{TInput,TResult}"/>.</summary>
public sealed class JobStart<TInput, TResult> where TInput : class
{
    private readonly CallDraft _draft;

    internal JobStart(CallDraft draft) => _draft = draft;

    /// <inheritdoc cref="OperationStart{TInput,TResult}.OnRecord(string,Func{TInput,Guid},Privilege)"/>
    public JobBuilder<RecordJobContext, TInput, TResult> OnRecord(
        string table, Func<TInput, Guid> id, Privilege privilege)
    {
        ArgumentNullException.ThrowIfNull(id);
        _draft.RecordId = input => id((TInput)input);
        return Targeting<RecordJobContext>(TargetKind.Record, table, privilege);
    }

    /// <inheritdoc cref="OperationStart{TInput,TResult}.OnRecord(string,Privilege)"/>
    public JobBuilder<RecordJobContext, TInput, TResult> OnRecord(string table, Privilege privilege) =>
        Targeting<RecordJobContext>(TargetKind.FoundRecord, table, privilege);

    /// <inheritdoc cref="OperationStart{TInput,TResult}.OnList"/>
    public JobBuilder<ListJobContext, TInput, TResult> OnList(string table) =>
        Targeting<ListJobContext>(TargetKind.List, table, Privilege.Read);

    /// <inheritdoc cref="OperationStart{TInput,TResult}.OnCreate"/>
    public JobBuilder<CreateJobContext, TInput, TResult> OnCreate(string table) =>
        Targeting<CreateJobContext>(TargetKind.Create, table, Privilege.Create);

    /// <inheritdoc cref="OperationStart{TInput,TResult}.WithoutRecord"/>
    public JobBuilder<JobContext, TInput, TResult> WithoutRecord(string reason)
    {
        _draft.Reason = reason;
        return Targeting<JobContext>(TargetKind.None, null, Privilege.None);
    }

    private JobBuilder<TContext, TInput, TResult> Targeting<TContext>(TargetKind target, string? table, Privilege privilege)
        where TContext : JobContext
    {
        _draft.Once("The first step").Target = target;
        _draft.Table = table;
        _draft.Privilege = privilege;
        return new(_draft);
    }
}

/// <summary>
/// A job. <c>Handle</c> ends the registration. Handlers can always start it; pages only after
/// <see cref="StartableByPages"/>.
/// </summary>
public sealed class JobBuilder<TContext, TInput, TResult> : CallBuilder<JobBuilder<TContext, TInput, TResult>, TInput>
    where TContext : JobContext
    where TInput : class
{
    internal JobBuilder(CallDraft draft) : base(draft) { }

    /// <summary>Lets pages start it with <c>POST /v1/{site}/jobs/{name}</c>.</summary>
    public JobBuilder<TContext, TInput, TResult> StartableByPages()
    {
        Draft.StartableByPages = true;
        return this;
    }

    /// <summary>
    /// Allows staff to start a new job from a failed or successful contact job. Every side effect can happen again.
    /// Only for non-public jobs without files. The current rule must still allow the original contact.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> Resubmittable()
    {
        Draft.Resubmittable = true;
        return this;
    }

    /// <summary>Who sees status, progress and result. Default <see cref="Rule.Owner"/>. A row rule is checked with Read.</summary>
    public JobBuilder<TContext, TInput, TResult> Watch(Rule rule)
    {
        Draft.Once(nameof(Watch)).SetWatch(rule);
        return this;
    }

    /// <summary>
    /// What must hold as well when the job is started or submitted again, and is not asked while it runs. A job that closes its record is allowed for open
    /// ones with <c>.Allow(Rule.Baseline()).AllowStart(Rule.Where("smp_status = 1"))</c>, and goes on after it has closed it.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> AllowStart(Rule rule)
    {
        Draft.Once(nameof(AllowStart)).SetStart(rule);
        return this;
    }

    /// <summary>Who may cancel. Default <see cref="Rule.Owner"/>. A row rule is checked with the job's own privilege.</summary>
    public JobBuilder<TContext, TInput, TResult> Cancel(Rule rule)
    {
        Draft.Once(nameof(Cancel)).SetCancel(rule);
        return this;
    }

    /// <summary>An input the job can wait for with <see cref="JobContext.WaitForAsync{TValue}(string, TimeSpan, CancellationToken)"/> or <see cref="JobContext.TryWaitForAsync{TValue}(string, TimeSpan, CancellationToken)"/>.</summary>
    /// <param name="name">Name of the input.</param>
    /// <param name="rule">Who may send it. Default <see cref="Rule.Owner"/>. A row rule is checked with the job's own privilege.</param>
    public JobBuilder<TContext, TInput, TResult> Input<TValue>(string name, Rule? rule = null) where TValue : class
    {
        Draft.Inputs.Add((name, typeof(TValue), rule is null ? null : Draft.Owner.Use(rule)));
        return this;
    }

    /// <summary>
    /// Declares the type of <see cref="JobProgress.Data"/> for the TypeScript contract. A report can still omit data.
    /// The worker checks every supplied value and writes only the declared shape.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> Progress<TData>()
    {
        Draft.Once(nameof(Progress)).Progress = typeof(TData);
        return this;
    }

    /// <summary>
    /// Give up the key of <c>Exclusive</c> during a wait for user input. The job must take it again before it resumes.
    /// Use only when other work can safely change the same data while the job waits. Delays, polls and retries keep the key.
    /// </summary>
    /// <param name="inputs">Names registered by <c>Input</c>. No names means every input.</param>
    public JobBuilder<TContext, TInput, TResult> ReleaseLockWhileWaiting(params string[] inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        Draft.Once(nameof(ReleaseLockWhileWaiting)).UnlockedWaits = [.. inputs];
        return this;
    }

    /// <summary>
    /// Release the key of <c>Exclusive</c> when this job ends, before <c>OnEnded</c> runs. Use only if the handler can overlap later work.
    /// By default the handler keeps the key until it ends, including between its attempts.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> ReleaseLockBeforeEndHandler()
    {
        Draft.Once(nameof(ReleaseLockBeforeEndHandler)).UnlockBeforeEnd = true;
        return this;
    }

    /// <summary>Attempts before the job fails. Default 5.</summary>
    public JobBuilder<TContext, TInput, TResult> Attempts(int count)
    {
        Draft.Once(nameof(Attempts)).Attempts = count;
        return this;
    }

    /// <summary>Pauses after ordinary failures, one per retry. The last repeats. An explicit RetryAfter still takes precedence.</summary>
    /// <param name="delays">One or more pauses from 100 milliseconds to one day. Default 10 seconds, 30 seconds, 2 minutes and 10 minutes.</param>
    /// <param name="jitter">Random variation as a fraction of each pause, from zero up to but excluding one. Default 0.2.</param>
    public JobBuilder<TContext, TInput, TResult> RetryDelays(IReadOnlyList<TimeSpan> delays, double jitter = 0.2)
    {
        Draft.Once(nameof(RetryDelays)).Retry = Schedule(nameof(RetryDelays), delays, jitter);
        return this;
    }

    /// <summary>
    /// Pauses when a dependency is unavailable, for both the job and its end work. An explicit RetryAfter still takes precedence.
    /// These waits do not count as failures.
    /// </summary>
    /// <param name="every">At most one day. Default five seconds, doubling up to 45 seconds.</param>
    /// <param name="jitter">Random extra time as a fraction of each pause, from zero up to but excluding one. Default 0.2.</param>
    public JobBuilder<TContext, TInput, TResult> OutageDelays(Backoff every, double jitter = 0.2)
    {
        ArgumentNullException.ThrowIfNull(every);
        Draft.Once(nameof(OutageDelays)).Outage = new OutageSchedule(every, jitter);
        if (every.Longest > TimeSpan.FromDays(1)) Draft.Problems.Add("OutageDelays needs pauses of at most one day.");
        CheckJitter(nameof(OutageDelays), jitter);
        return this;
    }

    /// <summary>Attempts for the end handler and starter notice together. The first worker to claim the work sets this limit. Default ten.</summary>
    public JobBuilder<TContext, TInput, TResult> EndAttempts(int count)
    {
        Draft.Once(nameof(EndAttempts)).EndAttempts = count;
        return this;
    }

    /// <summary>Pauses for the separate job that runs the end handler and starter notice. Same defaults and limits as <see cref="RetryDelays"/>.</summary>
    public JobBuilder<TContext, TInput, TResult> EndRetryDelays(IReadOnlyList<TimeSpan> delays, double jitter = 0.2)
    {
        Draft.Once(nameof(EndRetryDelays)).EndRetry = Schedule(nameof(EndRetryDelays), delays, jitter);
        return this;
    }

    /// <summary>Time per attempt and concurrency per site of the separate job that runs the end handler and starter notice. Default ten minutes and the general limits.</summary>
    public JobBuilder<TContext, TInput, TResult> EndLimits(TimeSpan timeLimit, int? runningPerSite = null)
    {
        Draft.Once(nameof(EndLimits)).EndTimeLimit = timeLimit;
        Draft.EndAtMost = runningPerSite;
        return this;
    }

    private RetrySchedule Schedule(string setting, IReadOnlyList<TimeSpan> delays, double jitter)
    {
        ArgumentNullException.ThrowIfNull(delays);
        var copy = delays.ToArray();
        if (copy.Length == 0 || copy.Any(delay => delay < TimeSpan.FromMilliseconds(100) || delay > TimeSpan.FromDays(1)))
            Draft.Problems.Add($"{setting} needs one or more delays between 100 milliseconds and one day.");
        CheckJitter(setting, jitter);
        return new RetrySchedule(copy, jitter);
    }

    private void CheckJitter(string setting, double jitter)
    {
        if (!(jitter >= 0 && jitter < 1)) Draft.Problems.Add($"{setting} needs jitter from zero up to but excluding one.");
    }

    /// <summary>
    /// How many of these jobs may run at once for one site, over all instances. Use it to protect a slow system. Default: only the
    /// general limits.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> AtMost(int runningPerSite)
    {
        Draft.Once(nameof(AtMost)).AtMost = runningPerSite;
        return this;
    }

    /// <summary>
    /// Only one unfinished job for each key, for one site and over all instances: <c>.OneAtATime(input => input.OrderId)</c>. A further start gets the
    /// job that exists when its caller may watch it, else <see cref="ErrorCode.Conflict"/> without its ID. The new input and file are discarded
    /// on reuse. A new job can start when the first ends.
    /// </summary>
    /// <param name="key">
    /// At most 200 characters, compared exactly. Null or empty does not limit this start. Only a hash of it is stored. It must depend on the input alone.
    /// </param>
    public JobBuilder<TContext, TInput, TResult> OneAtATime(Func<TInput, string?> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Draft.Once(nameof(OneAtATime)).SingleKey = input => key((TInput)input);
        return this;
    }

    /// <inheritdoc cref="OneAtATime(Func{TInput,string})"/>
    public JobBuilder<TContext, TInput, TResult> OneAtATime(Func<TInput, Guid> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return OneAtATime(input => key(input).ToString("D"));
    }

    /// <summary>
    /// Choose how to handle another start with the same key. Refusal gives <see cref="ErrorCode.Conflict"/> without the job ID.
    /// A caller must still pass Watch to reuse an unfinished job. A retry of the original request key still gets its original answer.
    /// </summary>
    /// <param name="key">The key of the job. A null or empty string leaves a start unrestricted.</param>
    /// <param name="whenRunning">Use Refuse to avoid disclosing whether the input or file matched.</param>
    public JobBuilder<TContext, TInput, TResult> OneAtATime(Func<TInput, string?> key, WhenRunning whenRunning)
    {
        if (!Enum.IsDefined(whenRunning)) throw new ArgumentOutOfRangeException(nameof(whenRunning));
        OneAtATime(key);
        Draft.WhenRunning = whenRunning;
        return this;
    }

    /// <inheritdoc cref="OneAtATime(Func{TInput,string},WhenRunning)"/>
    public JobBuilder<TContext, TInput, TResult> OneAtATime(Func<TInput, Guid> key, WhenRunning whenRunning)
    {
        ArgumentNullException.ThrowIfNull(key);
        return OneAtATime(input => key(input).ToString("D"), whenRunning);
    }

    /// <summary>
    /// Removes what people entered and what the job answered soon after its end: input, answers it waited for, result, progress, steps, failed items and
    /// failure texts. The job stays with its state, times and reference for <c>Retention:Jobs</c>. Use this when they hold personal data. A page then
    /// sees <c>discarded</c> instead of a result, and staff cannot start the job again.
    /// </summary>
    /// <param name="after">At least one minute. Default 10 minutes, so that a page that was away for a moment can still read the result.</param>
    /// <param name="afterFailure">For a job that failed, as long as staff should be able to retry it. Default one day, or <paramref name="after"/> if that is longer.</param>
    public JobBuilder<TContext, TInput, TResult> DiscardData(TimeSpan? after = null, TimeSpan? afterFailure = null)
    {
        Draft.Once("DiscardData or KeepData").DiscardsResult = true;
        Draft.DataAge = (after, afterFailure);
        return this;
    }

    /// <summary>Keeps the data as long as the job although the host called <see cref="PortaqorBuilder.DiscardResults"/>.</summary>
    public JobBuilder<TContext, TInput, TResult> KeepData()
    {
        Draft.Once("DiscardData or KeepData").DiscardsResult = false;
        return this;
    }

    /// <summary>
    /// Runs this class after every end of the job: success, failure, a cancellation, a lost worker, a missed deadline or lost access. Use it to undo
    /// what the job has prepared, such as a reservation. It runs at least once for each end, as a job of its own.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> OnEnded<THandler>() where THandler : class, IJobEndHandler<TInput>
    {
        Draft.Owner.Services.TryAddTransient<THandler>();
        return OnEnded(static (context, input, cancellationToken) => context.Call.Services.GetRequiredService<THandler>().EndedAsync(context, input, cancellationToken));
    }

    /// <inheritdoc cref="OnEnded{THandler}()"/>
    public JobBuilder<TContext, TInput, TResult> OnEnded(Func<EndedJobContext, TInput, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Draft.Once(nameof(OnEnded)).OnEnded = (context, input, cancellationToken) => handler(context, (TInput)input, cancellationToken);
        return this;
    }

    /// <summary>Runs the handler only after the selected outcomes.</summary>
    public JobBuilder<TContext, TInput, TResult> OnEnded<THandler>(IReadOnlyList<JobEnd> outcomes) where THandler : class, IJobEndHandler<TInput>
    {
        Draft.EndOutcomes = Outcomes(nameof(OnEnded), outcomes);
        return OnEnded<THandler>();
    }

    /// <summary>Runs the handler only after the selected outcomes.</summary>
    public JobBuilder<TContext, TInput, TResult> OnEnded(IReadOnlyList<JobEnd> outcomes, Func<EndedJobContext, TInput, CancellationToken, Task> handler)
    {
        Draft.EndOutcomes = Outcomes(nameof(OnEnded), outcomes);
        return OnEnded(handler);
    }

    private JobEnd[] Outcomes(string setting, IReadOnlyList<JobEnd> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var copy = outcomes.ToArray();
        if (copy.Length == 0 || copy.Any(outcome => !Enum.IsDefined(outcome))) Draft.Problems.Add($"{setting} needs one or more known outcomes.");
        return copy;
    }

    /// <summary>
    /// Sends the message <c>job.ended</c> with a <see cref="JobEnded"/> to the contact who started the job, once for every end, also when no page follows
    /// the job. Visitors and systems get none.
    /// </summary>
    /// <param name="delivery">To one active tab, stored until a page confirms it, or to all open tabs. The same for all jobs using this message name.</param>
    public JobBuilder<TContext, TInput, TResult> NotifyStarter(LiveDelivery delivery = LiveDelivery.OneActiveTab) =>
        NotifyStarter(new JobNoticeOptions { Delivery = delivery });

    /// <summary>Sends a direct message to the starting contact on the selected outcomes. Visitors and systems get none.</summary>
    public JobBuilder<TContext, TInput, TResult> NotifyStarter(JobNoticeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MessageName);
        Draft.Once(nameof(NotifyStarter)).Notice = options.Outcomes is { } selected ? options with { Outcomes = Outcomes(nameof(NotifyStarter), selected) } : options;
        if (Draft.Owner.Messages.Find(message => message.Name == options.MessageName && message.Type == typeof(JobEnded)) is { Type: not null } known)
        {
            if (known.IsBroadcast || known.Scopes.Length > 0) Draft.Problems.Add($"NotifyStarter requires {options.MessageName} to be a direct message.");
            if (known.Delivery != options.Delivery) Draft.Problems.Add($"NotifyStarter needs the same delivery for all jobs using {options.MessageName}.");
        }
        else
        {
            Draft.Owner.Message<JobEnded>(options.MessageName, options.Delivery);
        }

        return this;
    }

    /// <summary>
    /// Shows the unfinished jobs of a record to the followers of its scope, whoever started them: <c>.ShownOn("order", Rule.Roles("Editor"))</c>. They see the type,
    /// state and percentage, and in a scope with <c>TrackPresence(includeContactIds: true)</c> the contact who started the job, never its input, result, messages or
    /// progress data. The start, the progress and the end of a job reach their pages without code of yours.
    /// </summary>
    /// <param name="scope">A scope on the same table as this job, which needs <c>OnRecord</c>. Can be called once for each scope.</param>
    /// <param name="rule">
    /// Which followers see these jobs. It is checked on the row with Read, in addition to the rule of the scope, and again while a page is open.
    /// <see cref="Rule.Owner"/> does not fit, because contacts follow their own jobs by ID.
    /// </param>
    public JobBuilder<TContext, TInput, TResult> ShownOn(string scope, Rule rule) => ShownOn(scope, rule, null);

    /// <summary>Limits the initial job list and inherits the starter visibility from the scope.</summary>
    public JobBuilder<TContext, TInput, TResult> ShownOn(string scope, Rule rule, int listLimit) =>
        ShownOn(scope, rule, null, listLimit);

    /// <summary>Shows this job type to authorized followers of a record and controls the initial list and starter identity.</summary>
    /// <param name="scope">The record scope.</param>
    /// <param name="rule">Additional permission required on the row.</param>
    /// <param name="includeStarter">Defaults to the scope's presence setting. True requires TrackPresence with contact IDs.</param>
    /// <param name="listLimit">Number of latest unfinished jobs in each snapshot, from 1 to 50. Live changes still cover all jobs.</param>
    public JobBuilder<TContext, TInput, TResult> ShownOn(string scope, Rule rule, bool? includeStarter, int listLimit = 50)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Draft.ShownOn.Add((scope, Draft.Owner.Use(rule), includeStarter, listLimit));
        return this;
    }

    /// <summary>
    /// Limits the compact JSON progress data in live events and replay, from zero (none) to 1024 bytes (default).
    /// The job's authorized status read still includes the full report.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> LiveProgressData(int maxBytes)
    {
        Draft.Once(nameof(LiveProgressData)).LiveProgressBytes = maxBytes;
        return this;
    }

    /// <summary>
    /// Converts the stored input of an older version to the current one, for jobs accepted before an upgrade. Results of saved
    /// steps are not converted: give a step a new name when its result changes.
    /// </summary>
    public JobBuilder<TContext, TInput, TResult> FromVersion(int version, Func<JsonNode, JsonNode> convert)
    {
        ArgumentNullException.ThrowIfNull(convert);
        Draft.Converters.Add((version, convert));
        return this;
    }

    /// <summary>Lets the same contact follow, cancel and answer the job on these other sites of the same environment.</summary>
    public JobBuilder<TContext, TInput, TResult> SharedWith(params string[] sites)
    {
        Draft.Once(nameof(SharedWith)).SharedWith = sites;
        return this;
    }

    /// <summary>The code to run.</summary>
    public void Handle(Func<TContext, TInput, CancellationToken, Task<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Draft.SetHandler(async (context, input, cancellationToken) => await handler((TContext)context, (TInput)input, cancellationToken));
    }

    /// <summary>A class to run, created by dependency injection for each attempt.</summary>
    public void Handle<THandler>() where THandler : class, IHandler<TContext, TInput, TResult>
    {
        Draft.Owner.Services.TryAddTransient<THandler>();
        Draft.SetHandler(static async (context, input, cancellationToken) =>
            await context.Call.Services.GetRequiredService<THandler>().HandleAsync((TContext)context, (TInput)input, cancellationToken));
    }
}

/// <summary>Methods for operations and jobs that create rows.</summary>
public static class CreateBuilderExtensions
{
    /// <summary>
    /// Names the parent of the new rows, for Parent permissions and access paths. Portaqor checks the parent and writes the
    /// lookup itself.
    /// </summary>
    /// <param name="builder">The operation.</param>
    /// <param name="lookup">Lookup column of the new row.</param>
    /// <param name="table">Table of the parent.</param>
    /// <param name="id">Field of the input that holds the parent's ID.</param>
    public static OperationBuilder<CreateContext, TInput, TResult> Under<TInput, TResult>(
        this OperationBuilder<CreateContext, TInput, TResult> builder, string lookup, string table, Func<TInput, Guid> id)
        where TInput : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(id);
        builder.Draft.Once(nameof(Under)).Under = new UnderRule(lookup, table, input => id((TInput)input));
        return builder;
    }

    /// <inheritdoc cref="Under{TInput,TResult}(OperationBuilder{CreateContext,TInput,TResult},string,string,Func{TInput,Guid})"/>
    public static JobBuilder<CreateJobContext, TInput, TResult> Under<TInput, TResult>(
        this JobBuilder<CreateJobContext, TInput, TResult> builder, string lookup, string table, Func<TInput, Guid> id)
        where TInput : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(id);
        builder.Draft.Once(nameof(Under)).Under = new UnderRule(lookup, table, input => id((TInput)input));
        return builder;
    }
}

/// <summary>The code of an operation or job as a class, with its own services in the constructor.</summary>
public interface IHandler<in TContext, in TInput, TResult>
{
    /// <summary>Does the work.</summary>
    Task<TResult> HandleAsync(TContext context, TInput input, CancellationToken cancellationToken);
}

/// <summary>The code of an event or catch-up as a class, with its own services in the constructor.</summary>
public interface IHandler<in TContext, in TInput>
{
    /// <summary>Does the work.</summary>
    Task HandleAsync(TContext context, TInput input, CancellationToken cancellationToken);
}

/// <summary>The result of an operation or job that returns nothing. The page receives <c>{}</c>.</summary>
public sealed record None
{
    // The attribute lets it also be an input and the result of a step.
    [JsonConstructor]
    private None() { }

    /// <summary>The only value.</summary>
    public static None Value { get; } = new();
}

/// <summary>Files kept as Dataverse notes of a record.</summary>
public sealed class FilesBuilder : RuleBuilder<FilesBuilder>
{
    internal FilesBuilder(CallDraft draft) : base(draft) { }

    /// <summary>
    /// Required. The rule for the notes, in addition to the rule for the record. <see cref="Rule.Baseline"/> uses the portal's
    /// permissions on notes. Any other rule is asked about the record: Read for listing and downloading, Write for the rest.
    /// </summary>
    public FilesBuilder Notes(Rule rule)
    {
        Draft.Once(nameof(Notes)).SetNotes(rule);
        return this;
    }

    /// <summary>Required. The actions that exist.</summary>
    public FilesBuilder Can(FileActions actions)
    {
        Draft.Actions |= actions;
        return this;
    }

    /// <summary>
    /// Further privileges on the record that the caller must have for each of these actions, such as <see cref="Privilege.Write"/> for files that only editors see.
    /// </summary>
    /// <param name="privileges">Any except <see cref="Privilege.Create"/>.</param>
    public FilesBuilder RequiresAlso(Privilege privileges)
    {
        Draft.Once(nameof(RequiresAlso)).Also = privileges;
        return this;
    }

    /// <summary>
    /// Send a change notice after each successful upload, replacement or deletion. The scope must follow records of this
    /// table on every site where these files are available. Pages follow the record ID and read the list with their own permissions.
    /// </summary>
    public FilesBuilder AnnounceChanges(string scope)
    {
        Draft.Once(nameof(AnnounceChanges)).ChangeScope = scope ?? "";
        return this;
    }

    /// <summary>
    /// Stores only that an upload or a replacement succeeded, not the name, size and type of the file. Otherwise they stay in PostgreSQL for <c>Retention:RequestKeys</c>, so
    /// that a repeated call gets them again. With this it does nothing and gets <c>already_done</c>, and the page reads the list again.
    /// </summary>
    public FilesBuilder DiscardResult()
    {
        Draft.Once("DiscardResult or KeepResult").DiscardsResult = true;
        return this;
    }

    /// <summary>Stores the answer for a repeated call although the host called <see cref="PortaqorBuilder.DiscardResults"/>.</summary>
    public FilesBuilder KeepResult()
    {
        Draft.Once("DiscardResult or KeepResult").DiscardsResult = false;
        return this;
    }

    /// <summary>
    /// Keeps the response for repeated writes for at most this long after the request starts. The key itself still prevents
    /// another execution for its full retention period. Only nonempty JSON answers of at most 64 KiB can be kept.
    /// </summary>
    public FilesBuilder KeepResultFor(TimeSpan lifetime)
    {
        Draft.ResultLifetime = lifetime;
        return KeepResult();
    }

    /// <summary>Required for upload and replace: largest file and accepted types, such as <c>.pdf</c>.</summary>
    public FilesBuilder Accepts(int maxMb, params string[] extensions)
    {
        Draft.Once(nameof(Accepts)).File = (maxMb, extensions);
        return this;
    }

    /// <summary>
    /// Checks the file of this registration only, after the <see cref="IFileScanner"/> of the host. A file with a problem is refused with
    /// 400 before anything is written. The file waits in temporary storage during the check.
    /// </summary>
    public FilesBuilder ChecksFile<TCheck>() where TCheck : class, IFileCheck
    {
        Draft.Owner.Services.TryAddTransient<TCheck>();
        Draft.Once(nameof(ChecksFile)).FileCheck = new FileCheckRule(typeof(TCheck), static services => services.GetRequiredService<TCheck>());
        return this;
    }
}

/// <summary>What can be done with files.</summary>
[Flags]
public enum FileActions
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>List.</summary>
    List = 1,

    /// <summary>Download.</summary>
    Download = 2,

    /// <summary>Upload.</summary>
    Upload = 4,

    /// <summary>Replace a file the contact uploaded.</summary>
    Replace = 8,

    /// <summary>Delete a file the contact uploaded.</summary>
    Delete = 16,

    /// <summary>Everything.</summary>
    All = List | Download | Upload | Replace | Delete,
}

/// <summary>
/// Something pages can follow. Exactly one of <see cref="OnRecord"/> and <see cref="WithoutRecord"/> is required, and
/// <see cref="Allow"/>.
/// </summary>
public sealed class ScopeBuilder
{
    private readonly PortaqorBuilder _owner;
    private readonly ScopeDraft _draft;

    internal ScopeBuilder(PortaqorBuilder owner, ScopeDraft draft)
    {
        _owner = owner;
        _draft = draft;
    }

    /// <summary>One row of this table for each scope key. The rule is checked with Read, and with what <see cref="RequiresAlso"/> names.</summary>
    public ScopeBuilder OnRecord(string table)
    {
        _draft.Once(nameof(OnRecord)).Table = table;
        return this;
    }

    /// <summary>
    /// Keys chosen by the consumer: 1 to 64 letters, digits, <c>_</c> or <c>-</c>. A custom rule finds the key in
    /// <see cref="AccessQuestion.ScopeKey"/>.
    /// </summary>
    public ScopeBuilder WithoutRecord(string reason)
    {
        _draft.Once(nameof(WithoutRecord)).Reason = reason;
        return this;
    }

    /// <summary>Who may follow it.</summary>
    public ScopeBuilder Allow(Rule rule)
    {
        _draft.Once(nameof(Allow)).Rule = _owner.Use(rule);
        return this;
    }

    /// <summary>
    /// Further privileges on the row that a follower must have, such as <see cref="Privilege.Write"/> for a scope that only editors follow. Handlers
    /// that use the scope for a contact are checked in the same way. Only after <see cref="OnRecord"/>.
    /// </summary>
    /// <param name="privileges">Any except <see cref="Privilege.Create"/>.</param>
    public ScopeBuilder RequiresAlso(Privilege privileges)
    {
        _draft.Once(nameof(RequiresAlso)).Also = privileges;
        return this;
    }

    /// <summary>
    /// Maximum age of facts for a scope check. Zero always asks. Streams default to the host age capped at 30 seconds.
    /// An explicit <c>Live:MaxDecisionAge</c> replaces that cap and also limits this setting. The shortest followed
    /// scope age can tighten the contact check. A handler uses the shorter of its own age and this setting.
    /// </summary>
    public ScopeBuilder MaxDecisionAge(TimeSpan time)
    {
        _draft.Once(nameof(MaxDecisionAge)).MaxDecisionAge = time;
        return this;
    }

    /// <summary>
    /// Tighten the age of successful record checks for this scope. Zero asks for the row at every check.
    /// The host limit and <c>MaxDecisionAge</c> still apply. Use <c>RecheckEvery</c> for the interval on open streams.
    /// </summary>
    public ScopeBuilder MaxRecordAge(TimeSpan age)
    {
        _draft.Once(nameof(MaxRecordAge)).MaxRecordAge = age;
        return this;
    }

    /// <summary>
    /// Check this scope again on an open stream every second to one hour. A longer interval delays revocation.
    /// Contact and job checks keep their own schedules. An invalidation can require an earlier scope check.
    /// </summary>
    public ScopeBuilder RecheckEvery(TimeSpan time)
    {
        _draft.Once(nameof(RecheckEvery)).RecheckEvery = time;
        return this;
    }

    /// <summary>
    /// Count distinct contacts following keys of this scope on each site. Only opt in on scopes intended to indicate presence.
    /// </summary>
    /// <param name="includeContactIds">Allows server handlers to read the viewer IDs as well.</param>
    /// <param name="announceChanges">
    /// Tells every follower of a key when a contact joins it with a first page or leaves it with the last one. The event has only the scope and the key,
    /// never who it was: pages read what they may see through an operation of yours. A contact who comes back within moments is not announced.
    /// </param>
    public ScopeBuilder TrackPresence(bool includeContactIds = false, bool announceChanges = false)
    {
        _draft.Once(nameof(TrackPresence)).Presence = includeContactIds ? PresenceMode.Viewers : PresenceMode.Counts;
        _draft.AnnouncesPresence = announceChanges;
        return this;
    }

    /// <summary>
    /// Lets signed-in viewers exchange temporary messages on this site and key, with everybody or chosen viewers.
    /// By default viewers see entries sent since joining. Invited viewers join at selection.
    /// Tracks presence and gives pages opaque references to the viewers. Any participant can end a conversation for everybody in it.
    /// All data is lost on a database crash and deleted when the last participant leaves.
    /// </summary>
    /// <typeparam name="TMessage">Validated like operation input. Each message takes at most 4 KiB.</typeparam>
    /// <param name="keep">Maximum retained messages, from 1 to 100.</param>
    /// <param name="idle">End the conversation this long after the last send, from one second to 24 hours.</param>
    public ScopeBuilder Conversations<TMessage>(int keep, TimeSpan idle) where TMessage : class =>
        Conversations<TMessage>(keep, idle, ConversationOptions.Default);

    /// <summary>Choose history, audience, end permissions and limits for every conversation in this scope.</summary>
    public ScopeBuilder Conversations<TMessage>(int keep, TimeSpan idle, ConversationOptions options) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(options);
        _draft.Once(nameof(Conversations)).Conversation = (typeof(TMessage), keep, idle, options, null);
        return this;
    }

    /// <summary>
    /// Choose options by site and key after authorization on each request. Use a fast, deterministic function
    /// on all instances. A null result or invalid options deny the request.
    /// </summary>
    public ScopeBuilder Conversations<TMessage>(int keep, TimeSpan idle, Func<ConversationAddress, ConversationOptions?> choose) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(choose);
        _draft.Once(nameof(Conversations)).Conversation = (typeof(TMessage), keep, idle, ConversationOptions.Default, choose);
        return this;
    }

    /// <summary>
    /// Include these exact web role names in the server's view of each viewer. Needs <c>Details</c>.
    /// With no registration the handler receives no role names.
    /// </summary>
    public ScopeBuilder ViewerRoles(params string[] roles) => ViewerRoles(TimeSpan.FromHours(1), roles);

    /// <summary>
    /// Also limit how old the role information may be. Zero asks Dataverse on each read.
    /// The scope and calling registration may require fresher information.
    /// </summary>
    public ScopeBuilder ViewerRoles(TimeSpan maxAge, params string[] roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        _draft.Once(nameof(ViewerRoles)).ViewerRoles = (maxAge, [.. roles]);
        return this;
    }

    /// <summary>
    /// Pages may say more about their contact, such as the part of the form or that somebody is typing: <c>view.setPresence(value)</c> in the browser.
    /// Handlers read it with <see cref="ILivePresence.ViewersAsync{TDetails}"/>. Needs <see cref="TrackPresence(bool, bool)"/> with contact IDs, and always
    /// announces changes, also those of the details. They belong to the open page and end with it.
    /// </summary>
    /// <typeparam name="TDetails">
    /// Checked like the input of an operation: unknown, missing and repeated fields and values that break a validation attribute are refused. At most 1 KB.
    /// </typeparam>
    public ScopeBuilder Details<TDetails>() where TDetails : class => Details<TDetails>(announceChanges: true);

    /// <summary>Choose whether to announce changes to details and limit their encoded size to 1–1,024 bytes.
    /// Announcing details also announces joins and leaves. With silent details, TrackPresence still controls joins and leaves.</summary>
    public ScopeBuilder Details<TDetails>(bool announceChanges, int maxBytes = 1024) where TDetails : class
    {
        _draft.Once(nameof(Details)).Details = typeof(TDetails);
        _draft.AnnouncesDetails = announceChanges;
        _draft.MaxDetailBytes = maxBytes;
        return this;
    }

    /// <summary>
    /// Limit how long a poll counts towards presence on this scope. Zero stops renewals by these polls.
    /// Use 1 to 15 seconds for a visible page and 1 to 90 seconds when hidden. Other lease and permission limits still apply.
    /// </summary>
    public ScopeBuilder PollPresenceFor(TimeSpan foreground, TimeSpan hidden)
    {
        _draft.Once(nameof(PollPresenceFor)).PollPresence = (foreground, hidden);
        return this;
    }

    /// <summary>
    /// How long a contact still counts after the last page was closed, so that a change of page is no leave and join.
    /// The default is 1.2 seconds for scopes announcing changes and 5 seconds with details or conversations.
    /// </summary>
    /// <param name="time">
    /// Zero for no reload grace or 1 to 30 seconds. Conversation scopes allow up to five minutes after a stream closes.
    /// The contact still counts, can receive private messages and keeps presence-bound state during this wait.
    /// This does not extend an access grant, idle timeout or polling lease.
    /// </param>
    public ScopeBuilder LeaveAfter(TimeSpan time)
    {
        _draft.Once(nameof(LeaveAfter)).LeaveAfter = time;
        return this;
    }

    /// <summary>For hosts that were compiled against an older version.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ScopeBuilder TrackPresence(bool includeContactIds) => TrackPresence(includeContactIds, announceChanges: false);

    /// <summary>Limits this to the named sites.</summary>
    public ScopeBuilder OnSites(params string[] sites)
    {
        _draft.Once(nameof(OnSites)).Sites = sites;
        return this;
    }

    /// <summary>Also delivers events to pages of these other sites of the same environment. Each site's own rule applies.</summary>
    public ScopeBuilder SharedWith(params string[] sites)
    {
        _draft.Once(nameof(SharedWith)).SharedWith = sites;
        return this;
    }
}

/// <summary>A schedule. <see cref="Starts"/> is required.</summary>
public sealed class ScheduleBuilder
{
    private readonly ScheduleDraft _draft;

    internal ScheduleBuilder(ScheduleDraft draft) => _draft = draft;

    /// <summary>The job to start. Its start rule must accept <see cref="Rule.Systems"/>.</summary>
    public ScheduleBuilder Starts<TInput>(string job, TInput input) where TInput : class
    {
        _draft.Once(nameof(Starts)).Job = job;
        _draft.Input = input;
        return this;
    }

    /// <summary>
    /// How late the scheduler may queue the newest occurrence. Default five minutes. Use with <see cref="Missed.Skip"/>.
    /// Worker capacity can delay actual execution further.
    /// </summary>
    public ScheduleBuilder StartWithin(TimeSpan grace)
    {
        _draft.Once(nameof(StartWithin)).Grace = grace;
        return this;
    }

    /// <summary>What happens to times missed while no instance ran. Default <see cref="Missed.Skip"/>.</summary>
    public ScheduleBuilder MissedRuns(Missed missed)
    {
        _draft.Once(nameof(MissedRuns)).Missed = missed;
        return this;
    }

    /// <summary>
    /// The sites the job acts for, all in one environment. It runs once and belongs to the first one. Required when there are
    /// several environments; otherwise every site.
    /// </summary>
    public ScheduleBuilder OnSites(params string[] sites)
    {
        _draft.Once(nameof(OnSites)).Sites = sites;
        return this;
    }
}

/// <summary>What happens to missed runs of a schedule.</summary>
public enum Missed
{
    /// <summary>Nothing. The next time counts.</summary>
    Skip,

    /// <summary>One run makes up for all of them.</summary>
    RunOnce,
}
