using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Threshold;

/// <summary>
/// Every permission decision of Portaqor. Singleton, safe for concurrent use.
/// </summary>
/// <remarks>
/// <para>A missing, unknown, ambiguous or partial answer denies, is logged with its reason and is never cached.</para>
/// <para>
/// "Denied" is an answer of <see cref="DecideAsync"/>. The other methods throw <see cref="PortaqorException"/> with
/// <see cref="ErrorCode.Denied"/>, because a handler has nothing to do with a refusal. When Dataverse cannot be asked, every method
/// throws <see cref="ErrorCode.Unavailable"/>: that is no refusal, and callers must keep the two apart.
/// </para>
/// <para>The time of every method counts as <see cref="CallPart.Authorization"/> of the call.</para>
/// <para>
/// Every request and every <see cref="AccessQuestion"/> uses <see cref="CallState.ForCheck"/>. With the call itself, a bot check by POST would be
/// refused in a read-only operation, and a repeated check would wait at the gate that only its answer can open.
/// </para>
/// </remarks>
internal interface IAccessControl
{
    /// <summary>
    /// Evaluates the rule of a registration. For one record the row is read in the same query, with every declared column. For a
    /// list the answer can be allowed with <see cref="RowAccess.Refused"/>: nobody may see a row, and the page is empty.
    /// </summary>
    /// <remarks>It only answers. The caller takes the decision over with <see cref="CallState.Allow"/> or <see cref="CallState.Renew"/>.</remarks>
    Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Checks an update: declared columns, access columns, the row before and after, and both ends of every
    /// changed lookup. Undeclared columns and wrong value types throw <see cref="InvalidOperationException"/>, as they are mistakes
    /// of the handler. A row that changed since it was read, or was read more than 30 seconds ago, is read again with its rule.
    /// </summary>
    /// <remarks>
    /// <c>rules</c>: Those of the registration, or of notes.<br/>
    /// <c>values</c>: From <c>RowValues.From</c>.
    /// </remarks>
    Task<CheckedUpdate> CheckUpdateAsync(
        CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken);

    /// <summary>Checks new rows. One refused row does not stop the others.</summary>
    /// <returns>One answer for each row, in the same order.</returns>
    Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(
        CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken);

    /// <summary>Checks a deletion. Reads the row again, except when it is the one that the decision has just read for this right.</summary>
    Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken);

    /// <summary>Checks linking or unlinking over a declared many-to-many relationship.</summary>
    Task<CheckedLink> CheckLinkAsync(
        CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken);

    /// <summary>
    /// Decides about several scopes for one contact or visitor, with one query for each table. Never throws for a refusal or an
    /// outage: both are answers.
    /// </summary>
    /// <remarks>
    /// <c>call</c>: The receiver, on its own site.<br/>
    /// <c>maxAge</c>: As <see cref="AccessRequest.MaxAge"/>.<br/>
    /// <c>reasons</c>: Null, or as long as <c>scopes</c>: gets why a scope is not allowed. Only for staff, and it can cost further questions.
    /// </remarks>
    /// <returns>One answer for each scope, in the same order.</returns>
    Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(
        CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken);

    /// <summary>
    /// Tether calls it after every write to Dataverse, also through <see cref="IDataverse"/> and also when the answer was lost. Threshold
    /// ignores what no cached fact depends on, and clears the rest here and on the other instances. Never blocks and never throws.
    /// </summary>
    /// <remarks>
    /// <c>id</c>: The row. For a contact only its own entry is cleared. Null: several rows.<br/>
    /// <c>names</c>: The written columns, or the relationship. Null: the row was created or deleted.
    /// </remarks>
    void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names);

    /// <summary>
    /// Explains a decision step by step for developers. It asks for every step separately, so it is slow; only for
    /// <c>/explain</c> and tests.
    /// </summary>
    Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken);

    /// <summary>Whether the caller may create this row by the table permissions, for <see cref="AccessQuestion.MayCreateAsync"/>.</summary>
    /// <exception cref="PortaqorException">Dataverse cannot be asked.</exception>
    Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken);

    /// <summary>Use the evaluator's caller and freshness requirement, including a stricter scope or job check.</summary>
    Task<bool> MayCreateAsync(Caller caller, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        MayCreateAsync(caller.Call, table, values, cancellationToken);

    /// <summary>
    /// Refuses to update a row of a table whose stamp column for changes decides about access. <see cref="CheckUpdateAsync"/> asks it
    /// itself; this is for a write that does not come through there.
    /// </summary>
    Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ExplainAsync"/> for a whole operation. A call asks more than the rule of the operation, so the first line never ends at
    /// "allowed".
    /// </summary>
    /// <remarks>
    /// <c>notes</c>: The question about the notes, which a file operation asks after its own.<br/>
    /// <c>notAsked</c>: What only the run of the operation decides.<br/>
    /// <c>updates</c>: The table whose rows the operation updates, or null. A file operation with notes always writes it.
    /// </remarks>
    Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken);
}

/// <summary>What is asked.</summary>
internal sealed record AccessRequest
{
    public required CallState Call { get; init; }

    public required DataRules Rules { get; init; }

    /// <summary>A job needs a row grant even when a handler starts it from an operation or event.</summary>
    public bool IsJob { get; private init; }

    /// <summary>The row, for <see cref="TargetKind.Record"/>.</summary>
    public Guid? RecordId { get; init; }

    /// <summary>For the evaluator of a scope without a table.</summary>
    public string? ScopeKey { get; init; }

    /// <summary>The input that the evaluator sees. Null for watching or cancelling a job, for scopes and for files.</summary>
    public object? Input { get; init; }

    /// <summary>
    /// True when <see cref="Rule.Owner"/> holds: the originator started the job and still passes its start rule, or has the job key.
    /// Only Traverse sets it.
    /// </summary>
    public bool IsOwner { get; init; }

    /// <summary>
    /// How old facts may be. Threshold remembers the smallest age that was asked for a contact in the last minute and refreshes the contact
    /// before that age, together with up to 400 others. Otherwise 5,000 open pages that ask every 30 seconds would be 167 requests a second.
    /// </summary>
    public required TimeSpan MaxAge { get; init; }

    /// <summary>The question that starts a call or an attempt.</summary>
    public static AccessRequest For(CallState call, CallDefinition definition, object input) => new()
    {
        Call = call,
        Rules = definition.Data,
        IsJob = definition is JobDefinition,
        RecordId = definition.RecordId?.Invoke(input),
        Input = definition is OperationDefinition { IsFileAction: true } ? null : input,
        // A handler can start another job. Its own freshness requirement still applies to that decision.
        MaxAge = call.Definition is { } outer && outer.MaxDecisionAge < definition.MaxDecisionAge ? outer.MaxDecisionAge : definition.MaxDecisionAge,
    };

    /// <summary>The question before a job is stored. <see cref="For"/> is the one of its attempts.</summary>
    public static AccessRequest ForStart(CallState call, CallDefinition definition, object input) =>
        For(call, definition, input) with { Rules = definition is JobDefinition job ? job.Start : definition.Data };
}

/// <summary>The answer to an <see cref="AccessRequest"/>.</summary>
internal sealed record Decision
{
    private Decision() { }

    public bool IsAllowed { get; private init; }

    /// <summary>Rule and roles, for contexts, logs and audit. Also set on a refusal.</summary>
    public required AuthorizationInfo Authorization { get; init; }

    /// <summary>For the whole call. Null for a target without rows, and on a refusal.</summary>
    public RowAccess? Access { get; private init; }

    /// <summary>The checked row, for one record.</summary>
    public CheckedRow? Row { get; private init; }

    /// <summary>Why not, for logs only.</summary>
    public string? Reason { get; private init; }

    /// <summary>
    /// Refused only because no row fits: the rule left something to ask, and the answer of Dataverse was empty. Then the row may have been
    /// deleted by the first call of a repeated request. A missing role is never this.
    /// </summary>
    public bool NoRow { get; private init; }

    public static Decision Allowed(AuthorizationInfo authorization, RowAccess? access = null, CheckedRow? row = null) =>
        new() { IsAllowed = true, Authorization = authorization, Access = access, Row = row };

    public static Decision Denied(AuthorizationInfo authorization, string reason, bool noRow = false) =>
        new() { Authorization = authorization, Reason = reason, NoRow = noRow };
}

/// <summary>The answer for one scope.</summary>
internal enum ScopeAnswer
{
    Refused,
    Allowed,

    /// <summary>Dataverse cannot be asked. Hold the events and ask again.</summary>
    Unknown,
}

/// <summary>Makes <see cref="PortaqorContext.Access"/> and <see cref="PortaqorContext.Contacts"/> for a call. Singleton.</summary>
internal interface IAccessCacheFactory
{
    IAccessCache Create(CallState call);

    IContacts CreateContacts(CallState call);
}
