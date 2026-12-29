using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Threshold;
using Portaqor.Traverse;

namespace Portaqor.Calls;

/// <summary>What is running.</summary>
internal enum CallKind
{
    Operation,

    /// <summary>The request that starts a job, watches it or answers it. Consumer code runs only in rules.</summary>
    JobRequest,

    /// <summary>An attempt of a consumer's job.</summary>
    Job,

    /// <summary>An attempt of an incoming event.</summary>
    Event,

    /// <summary>A catch-up run.</summary>
    CatchUp,

    /// <summary>An attempt to send an outgoing webhook. No consumer code runs, so there is no context.</summary>
    Webhook,

    /// <summary>An attempt of the work after the end of a job.</summary>
    Ended,

    /// <summary>A live stream, event poll or notification request.</summary>
    Stream,
}

/// <summary>
/// One call or one attempt of a job: who, where, and what it has done so far. Every public context reads it, and every module gets
/// it as a parameter; there is no ambient call. Made by <see cref="CallFactory"/>.
/// </summary>
/// <remarks>
/// The members that a handler reaches are safe for concurrent use. The setters are for the code that runs the call (Pipeline,
/// Traverse, Rift) and are used before the handler starts.
/// </remarks>
internal sealed class CallState
{
    private AuditLimits NoteLimits => Definition?.Notes ?? _factory.HandlerNotes;

    public bool OmitResult { get; set; }

    private const string CutMark = " [cut]";

    private readonly CallFactory _factory;
    private readonly AsyncLocal<UnitOfWork?> _current = new();
    private readonly List<string> _auditNotes = [];
    private int _auditNotesLeftOut;
    private Lazy<ConcurrentQueue<object>>? _answers;
    private Lazy<IJobs>? _jobs;
    private Lazy<ILive>? _live;
    private Lazy<ISharedState>? _state;
    private Lazy<IAccessCache>? _access;
    private Lazy<IContacts>? _contacts;
    private Lazy<IWebhooks>? _webhooks;
    private Lazy<IRecord>? _record;
    private Lazy<IRecordList>? _list;
    private Lazy<INewRecords>? _newRecords;
    private Lazy<IReadOnlyList<SiteInfo>>? _siteInfos;
    private volatile Decision? _decision;
    private Lazy<LogScope>? _logScope;

    internal CallState(CallFactory factory, CallStart start)
        : this(factory, start, start.Timings ?? new CallTimings(factory.Time), new CallEffects(start.ReadOnly)) { }

    private CallState(CallFactory factory, CallStart start, CallTimings timings, CallEffects effects)
    {
        _factory = factory;
        Start = start;
        Timings = timings;
        Effects = effects;
    }

    // Authorization creates a separate context on each check. Most checks use none of the handler
    // services. Publish the lazy holder before invoking its factory so parallel callers see the
    // same instance or exception, even on their first access.
    private T Service<T>(ref Lazy<T>? slot, Func<CallState, T> create) =>
        (Volatile.Read(ref slot) ?? Install(ref slot, create)).Value;

    private Lazy<T> Install<T>(ref Lazy<T>? slot, Func<CallState, T> create)
    {
        var candidate = new Lazy<T>(() => create(this));
        return Interlocked.CompareExchange(ref slot, candidate, null) ?? candidate;
    }

    /// <summary>The sender left the service waiting for the body, or broke it off.</summary>
    public bool IsBodyUnsent { get; set; }

    /// <summary>True once the call starts serving events, so the stream's lifetime is excluded from response times.</summary>
    public bool IsEventStream { get; set; }

    /// <summary>What is known from the beginning.</summary>
    public CallStart Start { get; }

    public CallKind Kind => Start.Kind;

    /// <summary>Such as <c>operation case.update</c>.</summary>
    public string Name => Start.Name;

    public SiteRuntime Site => Start.Site;

    /// <summary>All sites that the work concerns, with <see cref="Site"/> first.</summary>
    public IReadOnlyList<SiteRuntime> Sites => Start.Sites ?? [Start.Site];

    public Originator Originator => Start.Originator;

    public bool IsPublic => Start.Originator.Kind is OriginatorKind.Visitor;

    public string Reference => Start.Reference;

    public IReadOnlyDictionary<string, string> Information => Start.Information;

    public IPAddress? ClientAddress => Start.ClientAddress;

    /// <summary>The scope of dependency injection for this call. Whoever made the call disposes it.</summary>
    public IServiceProvider Services => Start.Services;

    /// <summary>Null for streams and for work without a consumer registration.</summary>
    public CallDefinition? Definition => Start.Definition;

    /// <summary>The bound input. Null until it is read.</summary>
    public object? Input { get; set; }

    /// <summary>Of an operation that holds its lock from <c>Exclusive</c>. A job that it starts with the same lock goes on with it.</summary>
    public Guid? LockId { get; set; }

    /// <summary>What a job got from its waits. With <see cref="Input"/>, all that people entered for this call.</summary>
    public ConcurrentQueue<object> Answers => Service(ref _answers, static _ => new ConcurrentQueue<object>());

    /// <summary><see cref="Input"/> and <see cref="Answers"/>. Empty when nothing could be bound.</summary>
    public object[] Entered => Input is { } input ? [input, .. Answers] : [.. Answers];

    /// <summary>
    /// The newest decision about the call, from <see cref="Allow"/> or <see cref="Renew"/>. It can change while a handler runs, so read it
    /// again for every page of a list.
    /// </summary>
    public Decision? Decision => _decision;

    /// <summary>When <see cref="Decision"/> was taken over, as a timestamp of the clock.</summary>
    public long DecidedAt { get; private set; }

    /// <summary>
    /// The checked row, null when there is none. Tether replaces it after a read or a write. It is never taken away, also not by a deletion:
    /// <see cref="RecordDeleted"/> tells that.
    /// </summary>
    [DisallowNull]
    public CheckedRow? Row { get; set; }

    /// <summary>
    /// The call deleted the row that it was decided on. A repeated request then cannot pass the check and gets <c>already_done</c>.
    /// </summary>
    public bool RecordDeleted { get; private set; }

    /// <summary>
    /// The row that the call is about, also when it was refused: then it is only what the caller named. For the audit and the journal.
    /// </summary>
    public RowReference? About => Row is { } row ? new RowReference(row.Table, row.Id)
        : Definition is { RecordId: { } id, Data.Table: { } table } && Input is { } input ? new RowReference(table, id(input))
        : null;

    public AuthorizationInfo Authorization => Decision?.Authorization ?? new AuthorizationInfo(Definition?.Data.Rule.ToString() ?? "none", []);

    public CallGate Gate { get; } = new();

    /// <summary>
    /// The call belongs to a rule or a bot check. A request to a service is then a question and no effect, whatever its method is.
    /// </summary>
    public bool IsCheck { get; private init; }

    /// <summary>Staff switched on detailed logging for the contact, operation or job of this call.</summary>
    public bool IsDetailed => _factory.LogSwitches.IsDetailed(this);

    public CallEffects Effects { get; }

    public CallTimings Timings { get; }

    /// <summary>Members that only a job has.</summary>
    public IJobRun Run => Start.Run ?? throw Missing("job");

    /// <summary>Null outside a job.</summary>
    public JobLease? Lease => Start.Run?.Lease;

    public string EventId => Start.EventId ?? throw Missing("event ID");

    /// <summary>The file that came with the call. Set by Files before the handler runs.</summary>
    public IncomingFile File
    {
        get => field ?? throw (Definition is JobDefinition { File: not null }
            ? new InvalidOperationException($"{Name} has released its file. Keep what a later attempt needs in the result of a step.")
            : Missing("file, because AcceptsFile is not registered"));
        private set;
    }

    /// <summary>Null after a job has released its file.</summary>
    public void SetFile(IncomingFile? file) => File = file!;

    public IReadOnlyList<SiteInfo> SiteInfos => Service(ref _siteInfos, static call => [.. call.Sites.Select(site => site.Info)]);

    public ILogger Logger => _factory.HandlerLogger;

    public IJobs Jobs => Service(ref _jobs, static call => call._factory.Jobs.Create(call));

    public ILive Live => Service(ref _live, static call => call._factory.Live.CreateLive(call));

    public ISharedState State => Service(ref _state, static call => call._factory.Live.CreateState(call));

    public IAccessCache Access => Service(ref _access, static call => call._factory.Access.Create(call));

    public IContacts Contacts => Service(ref _contacts, static call => call._factory.Access.CreateContacts(call));

    public IWebhooks Webhooks => Service(ref _webhooks, static call => call._factory.Outbound.CreateWebhooks(call));

    public IRecord Record => Service(ref _record, static call =>
    {
        var row = call.Row ?? throw call.Missing("record");
        return call.SharesRecordCheck ? new SharedCheckRecord(row) : call._factory.Dataverse.CreateRecord(call, row);
    });

    public IRecordList List => Service(ref _list, static call => call._factory.Dataverse.CreateList(call));

    public INewRecords NewRecords => Service(ref _newRecords, static call => call._factory.Dataverse.CreateNewRecords(call));

    /// <summary>What the handler added to the audit entry. A last line says how many notes were too many.</summary>
    public IReadOnlyList<string> AuditNotes
    {
        get
        {
            lock (_auditNotes)
            {
                return _auditNotesLeftOut == 0 ? [.. _auditNotes]
                    : [.. _auditNotes, string.Create(CultureInfo.InvariantCulture, $"[left out: {_auditNotesLeftOut} more, because an entry has at most {NoteLimits.Count} notes]")];
            }
        }
    }

    public HttpClient CreateClient(string service) => _factory.Outbound.CreateClient(this, service);

    private bool SharesRecordCheck => Definition is OperationDefinition { SharesRecordCheck: true };

    public IDataverse AsApplication(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return SharesRecordCheck
            ? new SharedCheckApplication(() => _factory.Dataverse.CreateApplication(this, reason))
            : _factory.Dataverse.CreateApplication(this, reason);
    }

    /// <summary>Checks share the handler's effects and request budget, but can run before any access was granted.</summary>
    public void BeginDataverseEffect(string what)
    {
        if (IsCheck) throw new InvalidOperationException($"An access check can only read Dataverse. Move the {what} to the authorized handler.");
        if (SharesRecordCheck) throw SharedCheckRecord.Refused();
        Effects.Begin(what);
    }

    public void AddAuditNote(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var limits = NoteLimits;
        if (limits.Count == 0) return;
        lock (_auditNotes)
        {
            if (_auditNotes.Count >= limits.Count)
            {
                _auditNotesLeftOut++;
                return;
            }

            // After a cut the audit writer could no longer recognize a configured secret spanning the boundary.
            var clean = _factory.Redactor?.Redact(text) ?? text;
            if (clean.Length > limits.Characters)
            {
                var end = limits.Characters - CutMark.Length;
                clean = clean[..(char.IsHighSurrogate(clean[end - 1]) ? end - 1 : end)] + CutMark;
            }

            _auditNotes.Add(clean);
        }
    }

    /// <summary>
    /// Takes over the decision that starts the call, with its row. A refusal throws <see cref="ErrorCode.Denied"/>, and its rule and roles stay
    /// known for the audit.
    /// </summary>
    public void Allow(Decision decision)
    {
        (_decision, DecidedAt) = (decision, _factory.Time.GetTimestamp());
        ThrowIfRefused(decision);
        if (decision.Row is { } row) Row = row;
    }

    /// <summary>
    /// Takes over a later decision about a running job. <see cref="Row"/> stays, because the handler may have written a newer version
    /// meanwhile. A refusal throws <see cref="ErrorCode.Denied"/> and changes nothing.
    /// </summary>
    public void Renew(Decision decision)
    {
        ThrowIfRefused(decision);
        (_decision, DecidedAt) = (decision, _factory.Time.GetTimestamp());
    }

    /// <summary>Called after every successful deletion. Only the row of the call counts.</summary>
    public void MarkDeleted(string table, Guid id)
    {
        if (Row is { } row && row.Table == table && row.Id == id) RecordDeleted = true;
    }

    /// <summary>
    /// Stores something for the handler: with the result of the operation or step when there is one, else at once. This is the only
    /// way in which <see cref="IJobs"/>, <see cref="ILive"/>, <see cref="ISharedState"/> and <see cref="IWebhooks"/> write.
    /// </summary>
    /// <remarks>
    /// <c>what</c>: For the message in a read-only operation, such as "start of a job".<br/>
    /// <c>add</c>: Adds the statements. It runs before this method returns.
    /// </remarks>
    public async Task SaveAsync(string what, Action<UnitOfWork> add, CancellationToken cancellationToken)
    {
        Effects.ThrowIfReadOnly(what);
        await Gate.PassAsync(cancellationToken);
        if (_current.Value is { } current)
        {
            add(current);
            return;
        }

        await CommitNowAsync(add, cancellationToken);
    }

    /// <summary>
    /// Stores something at once, also inside an operation or step: what has to be known when that is interrupted. Adding it again must change nothing.
    /// </summary>
    public async Task SaveNowAsync(Action<UnitOfWork> add, CancellationToken cancellationToken)
    {
        await Gate.PassAsync(cancellationToken);
        await CommitNowAsync(add, cancellationToken);
    }

    /// <summary>
    /// <see cref="UnitOfWork.CommitAsync"/> for a unit of work of this call: the time is counted, and a lost job closes the gate, so that nothing
    /// leaves for other systems any more.
    /// </summary>
    public Task CommitAsync(UnitOfWork work, CancellationToken cancellationToken) => CommitAsync(() => work.CommitAsync(cancellationToken));

    /// <summary>The same with <see cref="UnitOfWork.CommitFinalAsync"/>.</summary>
    public Task CommitFinalAsync(UnitOfWork work) => CommitAsync(work.CommitFinalAsync);

    /// <summary>
    /// Runs consumer code with a unit of work that <see cref="SaveAsync"/> then uses, also in everything that the code starts. The
    /// caller commits it afterwards, or forgets it when the code failed.
    /// </summary>
    public async Task<T> InUnitOfWorkAsync<T>(UnitOfWork work, Func<Task<T>> run)
    {
        // Set inside an async method, so it ends with this method and never reaches the caller.
        _current.Value = work;
        return await run();
    }

    /// <summary>Where <see cref="SaveAsync"/> puts what is stored together. Null when everything is stored at once.</summary>
    public UnitOfWork? CurrentWork => _current.Value;

    /// <summary>
    /// The call as rules and bot checks use it: every <see cref="AccessQuestion"/> and every request of Threshold gets this one. It shares
    /// input, scope, timings and effects. It has a gate of its own, because the answer that opens a held gate cannot wait at that gate, and
    /// neither a decision nor a job.
    /// </summary>
    public CallState ForCheck() => IsCheck ? this : new(_factory, Start with { Run = null }, Timings, Effects) { IsCheck = true, Input = Input };

    /// <summary>
    /// The same originator and reference on another site, for rules that are evaluated there. It shares the scope, the timings and
    /// the services, and has no decision.
    /// </summary>
    public CallState ForSite(SiteRuntime site) => site == Site && Sites.Count == 1 ? this
        : _factory.Create(Start with { Site = site, Sites = null, Timings = Timings, ReadOnly = true, Run = null });

    /// <summary>For the journal: also keeps what is logged during a request.</summary>
    public LogScope LogScope => Service(ref _logScope, static call => new LogScope(call));

    /// <summary>
    /// Adds environment, site, originator and reference to every log entry until it is disposed. The contact is an ID, never a name.
    /// </summary>
    public IDisposable? BeginLogScope() => _factory.HandlerLogger.BeginScope(LogScope);

    private Task CommitNowAsync(Action<UnitOfWork> add, CancellationToken cancellationToken)
    {
        var own = _factory.Units.Begin(Lease);
        // Outside a step everything is stored again when the handler runs again, so after a lost answer it can as well be sent again.
        own.VerifyWith(static (_, _) => Task.FromResult(false));
        add(own);
        return CommitAsync(own, cancellationToken);
    }

    private async Task CommitAsync(Func<Task> commit)
    {
        try
        {
            using (Timings.Measure(CallPart.Database)) await commit();
        }
        catch (JobLostException exception)
        {
            Gate.Close(exception);
            throw;
        }
    }

    private static void ThrowIfRefused(Decision decision)
    {
        if (!decision.IsAllowed) throw new PortaqorException(ErrorCode.Denied, decision.Reason ?? "The rule does not allow this.");
    }

    private InvalidOperationException Missing(string what) => new($"{Name} has no {what}.");
}

/// <summary>What is known when a call starts. Immutable.</summary>
internal sealed record CallStart
{
    public required CallKind Kind { get; init; }

    public required string Name { get; init; }

    public required SiteRuntime Site { get; init; }

    /// <summary>With <see cref="Site"/> first. Null: only that site.</summary>
    public IReadOnlyList<SiteRuntime>? Sites { get; init; }

    public required Originator Originator { get; init; }

    /// <summary>SHA-256 of a visitor's key. It names the visitor in limits and stored rows.</summary>
    public byte[]? VisitorKeyHash { get; init; }

    public required string Reference { get; init; }

    public IReadOnlyDictionary<string, string> Information { get; init; } = new Dictionary<string, string>();

    /// <summary>After the trusted proxy. Null in jobs.</summary>
    public IPAddress? ClientAddress { get; init; }

    public required IServiceProvider Services { get; init; }

    public CallDefinition? Definition { get; init; }

    public bool ReadOnly { get; init; }

    public IJobRun? Run { get; init; }

    public string? EventId { get; init; }

    public ScheduleRun? Schedule { get; init; }

    /// <summary>To continue a measurement that began with the request.</summary>
    public CallTimings? Timings { get; init; }
}

/// <summary>The originator as one text, for logs, keys and stored rows.</summary>
internal static class OriginatorText
{
    /// <summary>
    /// <c>contact:{id}</c>, <c>system:{name}</c>, <c>schedule:{name}</c> or <c>visitor:{hash}</c>. Two different originators never
    /// have the same text.
    /// </summary>
    public static string Of(Originator originator, byte[]? visitorKeyHash = null) => originator.Kind switch
    {
        OriginatorKind.Contact => $"contact:{originator.ContactId:D}",
        OriginatorKind.System => $"system:{originator.Name}",
        OriginatorKind.Schedule => $"schedule:{originator.Name}",
        _ => $"visitor:{(visitorKeyHash is null ? "none" : Convert.ToHexStringLower(visitorKeyHash))}",
    };

    public static string Of(CallState call) => Of(call.Originator, call.Start.VisitorKeyHash);

    /// <summary>
    /// For columns that the erasure of a contact does not search, such as who cancelled a job: only <c>contact</c> or <c>visitor</c> for a
    /// person.
    /// </summary>
    public static string WithoutPerson(Originator originator) => originator.Kind switch
    {
        OriginatorKind.Contact => "contact",
        OriginatorKind.Visitor => "visitor",
        _ => Of(originator),
    };
}
