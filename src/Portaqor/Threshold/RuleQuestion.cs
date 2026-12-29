using Portaqor.Calls;
using Portaqor.Definitions;

namespace Portaqor.Threshold;

/// <summary>What a rule says: the rows that it allows, or why it allows none.</summary>
internal readonly record struct RuleAnswer
{
    private RuleAnswer(RowPredicate where, string? reason, bool isRefusal)
    {
        Where = where;
        Reason = reason;
        IsRefusal = isRefusal;
    }

    /// <summary><see cref="RowPredicate.Nothing"/> together with <see cref="Reason"/>. Without a row in question, everything means yes.</summary>
    public RowPredicate Where { get; }

    /// <summary>For logs and explanations. With names, never with values of rows.</summary>
    public string? Reason { get; }

    /// <summary>The caller is refused. Otherwise he may ask, and there is just no row for him: a list is empty then.</summary>
    public bool IsRefusal { get; }

    public bool IsNothing => Where is RowPredicate.NoRow;

    public static RuleAnswer Refuse(string reason) => new(RowPredicate.Nothing, reason, true);

    /// <summary><c>reason</c>: Why, when <c>where</c> is nothing.</summary>
    public static RuleAnswer Rows(RowPredicate where, string reason) => where is RowPredicate.NoRow ? new(where, reason, false) : new(where, null, false);

    /// <summary>The evaluator chose to enforce the checked rule. Reapply it for each privilege and way of acting.</summary>
    public bool FollowRule { get; private init; }

    public static RuleAnswer Follow { get; } = new(RowPredicate.Nothing, null, true) { FollowRule = true };

    /// <summary>Only an explicit denial can be presented as a missing right. Other refusals fail closed.</summary>
    public bool MissingRight { get; private init; }

    public static RuleAnswer NoRight(string reason) => new(RowPredicate.Nothing, reason, true) { MissingRight = true };

    public static RuleAnswer Yes { get; } = new(RowPredicate.Everything, null, false);
}

/// <summary>One question to a rule. Its answers of evaluators are shared with copies made by <c>with</c>.</summary>
internal sealed record RuleQuestion
{
    public required Caller Caller { get; init; }

    public required Rule Rule { get; init; }

    public required TargetKind Kind { get; init; }

    /// <summary>Null when no row is concerned.</summary>
    public string? Table { get; init; }

    /// <summary>All must be allowed.</summary>
    public Privilege Privileges { get; init; }

    /// <summary>What an access path is asked for in place of a privilege, <see cref="DataRules.ForPath"/>.</summary>
    public Func<Privilege, Privilege> ForPath { get; init; } = static privilege => privilege;

    public Guid? RecordId { get; init; }

    /// <summary>What <c>Rule.Baseline()</c> stands for in this question, on a site with enhanced authorization.</summary>
    public BaselineAs Baseline { get; init; }

    /// <summary>
    /// For a new row below a parent: the rule is also asked whether rows may be linked to that parent. The row in <see cref="Parent"/> is the one the
    /// input names. Null for notes, whose record the file operation asks for itself.
    /// </summary>
    public UnderRule? Under { get; init; }

    /// <summary>For a new row.</summary>
    public RowReference? Parent { get; init; }

    public string? ScopeKey { get; init; }

    public object? Input { get; init; }

    public bool IsOwner { get; init; }

    /// <summary>What an evaluator sees as <see cref="AccessQuestion.Changes"/>.</summary>
    public IReadOnlyDictionary<string, object?>? Changes { get; init; }

    public Evaluations Evaluations { get; init; } = new();

    public CallState Call => Caller.Call;
}

/// <summary>What the table-permission baseline stands for in one evaluation of a rule.</summary>
internal enum BaselineAs
{
    /// <summary>The table permissions and the stored record filters, for a query of the application that they have to limit alone.</summary>
    Filtered,

    /// <summary>The table permissions only, because Dataverse applies the filters to the user of the contact.</summary>
    Permissions,

    /// <summary>No row, to see what the rest of the rule allows alone.</summary>
    Nothing,

    /// <summary>Every row, to see what the rest of the rule demands beside the baseline.</summary>
    Everything,
}

/// <summary>
/// What the evaluators, and the rules that ask Dataverse for a yes or no, said within one check. Each one is asked once, and its answer is forgotten with
/// the check.
/// </summary>
internal sealed class Evaluations
{
    private readonly Dictionary<Rule, RuleAnswer> _answers = [];

    /// <summary>An oversized access path or unreadable record filter could leave a list incomplete.</summary>
    public string? Overflow { get; set; }

    /// <summary>
    /// An evaluator could not ask Dataverse or a service. It counts as "no", but when the whole answer is "no", the caller must hear that it
    /// is an outage and no refusal.
    /// </summary>
    public PortaqorException? Outage { get; set; }

    public bool TryGet(Rule rule, out RuleAnswer answer) => _answers.TryGetValue(rule, out answer);

    public void Add(Rule rule, RuleAnswer answer) => _answers.Add(rule, answer);

    /// <summary>The same answers, but some evaluators are asked again.</summary>
    public Evaluations Without(Func<Rule, bool> isAskedAgain)
    {
        var copy = new Evaluations { Outage = Outage, Overflow = Overflow };
        foreach (var (rule, answer) in _answers.Where(entry => !isAskedAgain(entry.Key))) copy.Add(rule, answer);
        return copy;
    }

    /// <summary>Call it before a refusal is given to anybody.</summary>
    public void ThrowIfOutage()
    {
        if (Outage is { } outage) throw new PortaqorException(ErrorCode.Unavailable, outage.Message, outage) { RetryAfter = outage.RetryAfter };
    }
}
