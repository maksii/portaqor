using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Calls;

namespace Portaqor;

/// <summary>
/// Decides whether something is allowed. There is no "not", because a failed check could then grant access.
/// </summary>
/// <remarks>
/// <see cref="Baseline"/>, <see cref="Path"/> and <see cref="Custom{TEvaluator}"/> decide about rows. The others decide only
/// about the caller. Used alone on a record or a list, they open <b>every</b> row of the table to that caller; combine them
/// with a row rule through <see cref="All"/> to narrow it.
/// </remarks>
public abstract class Rule
{
    private protected Rule() { }

    // Rules are immutable. Reuse the same description in the journal and on each record key.
    private string? _description;
    internal string Description => _description ??= ToString()!;

    /// <summary>The portal's web roles and table permissions, in the permission model named for the site.</summary>
    public static Rule Baseline() => new BaselineRule();

    /// <summary>The access path with this name in <c>Portaqor:AccessPaths</c>.</summary>
    public static Rule Path(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new PathRule(name);
    }

    /// <summary>The consumer's own code. Its answer is never cached.</summary>
    /// <param name="decidesBy">
    /// Columns of the row that the evaluator looks at. A write that changes one of them asks the evaluator again, with
    /// <see cref="AccessQuestion.Changes"/>, and needs <c>ChangesAccess</c>. Portaqor cannot know them: a column that is missing
    /// here can move a row to where the evaluator would have refused it.
    /// </param>
    public static Rule Custom<TEvaluator>(params string[] decidesBy) where TEvaluator : class, IAccessEvaluator =>
        Evaluator<TEvaluator>(null, decidesBy);

    /// <summary>
    /// Ask your evaluator for the final decision, with the result of a baseline, path or role check in
    /// <see cref="AccessQuestion.Advice"/>. Only active contacts qualify. An unsupported check refuses before your code runs.
    /// Return <see cref="AccessAnswer.FollowRule"/> to enforce the checked rule, or make an independent decision.
    /// </summary>
    public static Rule Advised<TEvaluator>(Rule rule, params string[] decidesBy) where TEvaluator : class, IAccessEvaluator
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule is not (BaselineRule or PathRule or RolesRule))
            throw new ArgumentException("Check a baseline, path or role. Combine the result with other rules using All or Any.", nameof(rule));
        return Evaluator<TEvaluator>(rule, decidesBy);
    }

    private static CustomRule Evaluator<TEvaluator>(Rule? advice, string[] decidesBy) where TEvaluator : class, IAccessEvaluator
    {
        ArgumentNullException.ThrowIfNull(decidesBy);
        return new CustomRule(
            typeof(TEvaluator),
            [.. decidesBy],
            static services => services.TryAddTransient<TEvaluator>(),
            static services => services.GetRequiredService<TEvaluator>(), advice);
    }

    /// <summary>A signed-in contact with at least one of these web roles on the site of the call.</summary>
    public static Rule Roles(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length == 0 || names.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("Name at least one web role.", nameof(names));
        return new RolesRule([.. names]);
    }

    /// <summary>Any signed-in, active contact.</summary>
    public static Rule SignedIn() => new SignedInRule();

    /// <summary>Registered systems and schedules. Used for jobs that they start, cancel or answer.</summary>
    public static Rule Systems() => new SystemsRule();

    /// <summary>Only these named incoming callers. Schedules, contacts and visitors cannot satisfy this rule.</summary>
    public static Rule Callers(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Length == 0 || names.Any(name => !Names.IsRegistration(name) || name is Definitions.WorkNames.WebhookOriginator or Definitions.WorkNames.EndedOriginator))
            throw new ArgumentException("Supply at least one valid incoming caller name.", nameof(names));
        return new CallersRule([.. names]);
    }

    /// <summary>
    /// Only for watching, cancelling or answering a job: the contact who started it and still passes the start rule, or the
    /// visitor who holds the job key.
    /// </summary>
    public static Rule Owner() => new OwnerRule();

    /// <summary>
    /// The caller may create a row in another table, by the table permissions of the site. Use it when a handler creates that row as the application. The
    /// check is the one that a create by the caller goes through, with the parents, both append rights, and every web role.
    /// </summary>
    /// <param name="table">Table of the new row.</param>
    /// <param name="values">
    /// The columns that the permissions can depend on, such as <c>new { smp_orderid = input.OrderId }</c>. An ID is enough for a lookup to one table;
    /// otherwise use a <see cref="RowReference"/>. An empty ID refuses.
    /// </param>
    public static Rule MayCreate<TInput>(string table, Func<TInput, object> values) where TInput : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(values);
        return new MayCreateRule(table, null, typeof(TInput), input => values((TInput)input));
    }

    /// <summary>
    /// The caller may create a row in another table below the record of this registration. It needs no input, so it also fits scopes and <c>Watch</c>.
    /// </summary>
    /// <param name="table">Table of the new row.</param>
    /// <param name="lookup">Its lookup to the record. Null: a row without a parent.</param>
    public static Rule MayCreate(string table, string? lookup = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        if (lookup is not null && !Names.IsColumn(lookup)) throw new ArgumentException($"'{lookup}' is not a column name. Use {Names.ColumnForm}.", nameof(lookup));
        return new MayCreateRule(table, lookup, null, null);
    }

    /// <summary>
    /// The record, or each row of a list, fits these conditions, such as <c>"smp_status in [1, 2]"</c>. They are part of the query that reads the row, and
    /// are written as in <c>Portaqor:AccessPaths</c>. All of them must hold.
    /// </summary>
    /// <remarks>
    /// It says nothing about the caller, so combine it with a rule that does: <c>Rule.All(Rule.Baseline(), Rule.Where("smp_status = 1"))</c>. The row is
    /// judged as it is before the operation, so an operation for open orders can close one.
    /// </remarks>
    public static Rule Where(params string[] conditions) => new WhereRule(Conditions(conditions));

    /// <summary>
    /// Another row that the input names fits these conditions, such as the parent of a new row. The application asks for it once in each check. Nothing is said
    /// about the caller, as with <see cref="Where"/>.
    /// </summary>
    /// <param name="table">Table of the other row.</param>
    /// <param name="id">Field of the input. An empty ID refuses.</param>
    /// <param name="conditions">As for <see cref="Where"/>.</param>
    public static Rule WhereRow<TInput>(string table, Func<TInput, Guid> id, params string[] conditions) where TInput : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(id);
        return new WhereRowRule(table, typeof(TInput), input => id((TInput)input), Conditions(conditions));
    }

    private static IReadOnlyList<Configuration.PathCondition> Conditions(string[] conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        if (conditions.Length == 0) throw new ArgumentException("Name at least one condition.", nameof(conditions));
        return [.. conditions.Select(Parse)];

        static Configuration.PathCondition Parse(string text)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text, nameof(conditions));
            try
            {
                return Configuration.PathConditionParser.Parse(text);
            }
            catch (FormatException problem)
            {
                throw new ArgumentException($"The condition \"{text}\" {problem.Message}", nameof(conditions), problem);
            }
        }
    }

    /// <summary>Every rule must allow. For a list, only rows that all of them allow.</summary>
    public static Rule All(params Rule[] rules) => new AllRule(Parts(rules));

    /// <summary>At least one rule must allow. For a list, rows that any of them allows.</summary>
    public static Rule Any(params Rule[] rules) => new AnyRule(Parts(rules));

    /// <summary>This rule and every rule inside it.</summary>
    internal virtual IEnumerable<Rule> SelfAndParts() => [this];

    /// <summary>
    /// Whether the rule can refuse somebody for the lack of a privilege. The others answer the same for each: whoever has the web role of <see cref="Roles"/>, for
    /// example, may do anything. In "all" one part is enough, and of "any" it must hold for one, because the others are open on purpose.
    /// MayCreate asks for Create on its own table, independently of the privileges on this row.
    /// </summary>
    internal bool AsksForPrivileges => SelfAndParts().Any(part => part is BaselineRule or PathRule or CustomRule);

    /// <summary>Whether everybody who passes was looked at. A condition on a row alone would open the row to anybody.</summary>
    internal virtual bool IsAboutCaller => true;

    /// <summary>Whether the answer can be another one for each row, so that it is no good for several rows at once.</summary>
    internal bool AsksEachRow => SelfAndParts().Any(part => part is CustomRule or MayCreateRule { Lookup: not null });

    internal bool Contains<TRule>() where TRule : Rule => SelfAndParts().Any(part => part is TRule);

    // "All" of nothing would allow everything, so an empty or incomplete list never becomes a rule.
    private static IReadOnlyList<Rule> Parts(Rule[] rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Length == 0 || rules.Any(rule => rule is null)) throw new ArgumentException("Name at least one rule, and no null.", nameof(rules));
        return [.. rules];
    }
}

/// <summary>What is done to a row. Combine values when an operation does several things.</summary>
[Flags]
public enum Privilege
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Read. Added automatically when an operation declares columns to read.</summary>
    Read = 1,

    /// <summary>Create.</summary>
    Create = 2,

    /// <summary>Update. Needed for declared columns to write.</summary>
    Write = 4,

    /// <summary>Delete.</summary>
    Delete = 8,

    /// <summary>Be linked to by another row.</summary>
    Append = 16,

    /// <summary>Link to another row.</summary>
    AppendTo = 32,
}

/// <summary>
/// A consumer's own access check. An exception or an answer that does not fit denies. No answer in time (5 seconds by default), a
/// <see cref="TimeoutException"/> or a cancelled task allows nothing either, but the caller gets <see cref="ErrorCode.Unavailable"/> and can ask again.
/// </summary>
public interface IAccessEvaluator
{
    /// <summary>Answers one question. It may be asked again while a page follows a record or a job runs.</summary>
    Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken);
}

/// <summary>What a checked rule says before the application decides.</summary>
public enum AdviceOutcome
{
    /// <summary>The rule gives the caller no access to this target. A missing row has the same outcome.</summary>
    InsufficientRights,

    /// <summary>A row filter applies. Which rows pass depends on the query or the values written.</summary>
    Conditional,

    /// <summary>The checked rule allows the requested privileges. Other checks still apply.</summary>
    Allowed,
}

/// <summary>Server-side advice for one decision. A failure to check a rule never becomes advice.</summary>
/// <param name="Rule">Which rule was checked.</param>
/// <param name="Outcome">Result for the requested privileges together.</param>
/// <param name="MissingPrivilege">First requested right that failed, or None for caller checks or when no right was refused.</param>
/// <param name="Reason">Why the rule refused, for the evaluator only. Never send it to the page.</param>
public sealed record RuleAdvice(string Rule, AdviceOutcome Outcome, Privilege MissingPrivilege, string? Reason);

/// <summary>What an <see cref="IAccessEvaluator"/> or <see cref="IBotCheck"/> has to decide.</summary>
/// <remarks>
/// <see cref="Table"/> is null when nothing in Dataverse is concerned. With a table, <see cref="RecordId"/> is set for one known
/// row, <see cref="Privilege"/> contains <see cref="Privilege.Create"/> for a new row, and otherwise the question is about a list
/// or a record that the evaluator must find.
/// </remarks>
public class AccessQuestion
{
    private readonly CallState? _call;
    private readonly QuestionTarget? _target;
    private readonly Threshold.Caller? _caller;

    /// <summary>For Portaqor and for tests.</summary>
    protected internal AccessQuestion() { }

    internal AccessQuestion(CallState call, QuestionTarget target, RuleAdvice? advice = null, Threshold.Caller? caller = null)
    {
        _call = call;
        _target = target;
        Advice = advice;
        _caller = caller;
        WebRoles = caller?.RoleNames ?? [];
    }

    private CallState Call => _call ?? throw new NotSupportedException("A test must override this member.");

    private QuestionTarget Target => _target ?? throw new NotSupportedException("A test must override this member.");

    /// <summary>Result for <see cref="Rule.Advised{TEvaluator}"/>. Null for ordinary evaluators and bot checks.</summary>
    public virtual RuleAdvice? Advice { get; }

    /// <summary>Unambiguous web role names of the active contact on this site, as matched by <see cref="Rule.Roles"/>.</summary>
    public virtual IReadOnlyList<string> WebRoles { get; } = [];

    /// <summary>Who asks.</summary>
    public virtual Originator Originator => Call.Originator;

    /// <summary>The site of the call.</summary>
    public virtual SiteInfo Site => Call.Site.Info;

    /// <summary>Table of the row, or null.</summary>
    public virtual string? Table => Target.Table;

    /// <summary>What will be done to the row.</summary>
    public virtual Privilege Privilege => Target.Privilege;

    /// <summary>The row, when it is known.</summary>
    public virtual Guid? RecordId => Target.RecordId;

    /// <summary>For a new row, the parent named by <c>Under</c>.</summary>
    public virtual RowReference? Parent => Target.Parent;

    /// <summary>For a scope without a record, the key the page asks for.</summary>
    public virtual string? ScopeKey => Target.ScopeKey;

    /// <summary>The validated input of the operation or job. Null for scopes and files.</summary>
    public virtual object? Input => Target.Input;

    /// <summary>
    /// The values about to be written, by column. Null in the first question. Filled before a row is created, and before a column
    /// named in <c>decidesBy</c> changes.
    /// </summary>
    public virtual IReadOnlyDictionary<string, object?>? Changes => Target.Changes;

    /// <summary>Address of a public visitor. Null for everybody else.</summary>
    public virtual IPAddress? ClientAddress => Call.IsPublic ? Call.ClientAddress : null;

    /// <summary>
    /// Whether the caller may create this row in another table, by the table permissions of the site. The same question as
    /// <see cref="Rule.MayCreate{TInput}"/>. An outage throws, and then the whole check is <see cref="ErrorCode.Unavailable"/>.
    /// </summary>
    /// <param name="table">Table of the new row.</param>
    /// <param name="values">The columns that the permissions can depend on, or null for none.</param>
    /// <param name="cancellationToken">Ends with the check.</param>
    public virtual Task<bool> MayCreateAsync(string table, object? values, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        var access = Call.Services.GetRequiredService<Threshold.IAccessControl>();
        Dictionary<string, object?> row = values is null ? [] : RowValues.From(values);
        return _caller is { } caller
            ? access.MayCreateAsync(caller, table, row, cancellationToken)
            : access.MayCreateAsync(Call, table, row, cancellationToken);
    }

    /// <inheritdoc cref="PortaqorContext.Service"/>
    public virtual HttpClient Service(string name) => Call.CreateClient(name);

    /// <summary>
    /// Reads Dataverse with the application user's rights. The reason is logged. During a check, writes,
    /// actions and token requests throw <see cref="InvalidOperationException"/>. Make changes in the authorized handler.
    /// </summary>
    public virtual IDataverse AsApplication(string reason) => Call.AsApplication(reason);
}

/// <summary>Which answer an <see cref="AccessAnswer"/> is.</summary>
public enum AccessAnswerKind
{
    /// <summary><see cref="AccessAnswer.Deny"/>.</summary>
    Deny = 0,

    /// <summary><see cref="AccessAnswer.Allow"/>.</summary>
    Allow = 1,

    /// <summary><see cref="AccessAnswer.AllowOnly"/>.</summary>
    AllowOnly = 2,

    /// <summary><see cref="AccessAnswer.AllowAll"/>.</summary>
    AllowAll = 3,

    /// <summary><see cref="AccessAnswer.FollowRule"/>.</summary>
    FollowRule = 4,
}

/// <summary>Answer of an <see cref="IAccessEvaluator"/>. Its properties are for tests of an evaluator.</summary>
public sealed class AccessAnswer
{
    private AccessAnswer(AccessAnswerKind kind, IReadOnlyCollection<Guid> recordIds, string? reason)
    {
        Kind = kind;
        RecordIds = recordIds;
        Reason = reason;
    }

    /// <summary>Which of the answers this is.</summary>
    public AccessAnswerKind Kind { get; }

    /// <summary>The rows of <see cref="AllowOnly"/>, else empty.</summary>
    public IReadOnlyCollection<Guid> RecordIds { get; }

    /// <summary>The reason of <see cref="Deny"/>, else null. Only for logs and tests: never send it to the page.</summary>
    public string? Reason { get; }

    /// <summary>
    /// Allows the known row, the new row, or something without a row. For a list, and for a record the evaluator must find, this
    /// answer denies: name the rows.
    /// </summary>
    public static AccessAnswer Allow() => new(AccessAnswerKind.Allow, [], null);

    /// <summary>Enforce the rule checked by <see cref="Rule.Advised{TEvaluator}"/>, including all row filters. Refuses without advice.</summary>
    public static AccessAnswer FollowRule() => new(AccessAnswerKind.FollowRule, [], null);

    /// <summary>Allows these rows. For a record the evaluator must find, exactly one.</summary>
    public static AccessAnswer AllowOnly(params IReadOnlyCollection<Guid> recordIds)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        return new(AccessAnswerKind.AllowOnly, [.. recordIds], null);
    }

    /// <summary>For a list: allows every row of the table.</summary>
    public static AccessAnswer AllowAll() => new(AccessAnswerKind.AllowAll, [], null);

    /// <summary>Refuses. The reason is logged and never sent to the page.</summary>
    public static AccessAnswer Deny(string reason) => new(AccessAnswerKind.Deny, [], reason);
}

/// <summary>Checks a CAPTCHA answer with the provider the consumer chose.</summary>
public interface IBotCheck
{
    /// <summary>True when the visitor passed. Without an answer nobody passes.</summary>
    /// <remarks>
    /// The page gets <c>denied</c> after false or an exception. After a timeout, or a <see cref="PortaqorException"/> with
    /// <see cref="ErrorCode.Unavailable"/> or <see cref="ErrorCode.Limited"/>, it gets <c>unavailable</c>, because the provider has not said no.
    /// </remarks>
    /// <param name="answer">The value the page received from the provider. Never empty.</param>
    /// <param name="question">The call to decide about.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken);
}

/// <summary>Limits of a public operation or job. All are required. The two numbers of calls are counted over all instances.</summary>
/// <param name="BodyKb">Largest request, without a file.</param>
/// <param name="Seconds">Longest duration of the request. For an operation it takes the place of <c>TimeLimit</c>.</param>
/// <param name="PerAddressPerMinute">Calls from one address.</param>
/// <param name="PerReferencePerHour">Calls from one address for one reference value, so that guessing is slow.</param>
public sealed record PublicLimits(int BodyKb, int Seconds, int PerAddressPerMinute, int PerReferencePerHour);
