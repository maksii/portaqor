using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;

namespace Portaqor;

// The closed set of rules. Threshold translates them; ToString is the text in logs, audit and AuthorizationInfo.

internal sealed class BaselineRule : Rule
{
    public override string ToString() => "baseline";
}

internal sealed class PathRule(string name) : Rule
{
    public string Name { get; } = name;

    public override string ToString() => $"path({Name})";
}

/// <summary>Resolves the evaluator from the services of the call, so that it can have scoped services of the consumer.</summary>
internal sealed class CustomRule(
    Type evaluator, IReadOnlyList<string> decidesBy, Action<IServiceCollection> register, Func<IServiceProvider, IAccessEvaluator> create, Rule? advice) : Rule
{
    public Type Evaluator { get; } = evaluator;

    public IReadOnlyList<string> DecidesBy { get; } = decidesBy;

    public Action<IServiceCollection> Register { get; } = register;

    public Func<IServiceProvider, IAccessEvaluator> Create { get; } = create;

    public Rule? Advice { get; } = advice;

    internal override IEnumerable<Rule> SelfAndParts() => Advice is null ? [this] : [this, Advice];

    public override string ToString() => Advice is null ? $"custom({Evaluator.Name})" : $"advised({Evaluator.Name}, {Advice})";
}

internal sealed class RolesRule(IReadOnlyList<string> names) : Rule
{
    public IReadOnlyList<string> Names { get; } = names;

    public override string ToString() => $"roles({string.Join(", ", Names)})";
}

internal sealed class SignedInRule : Rule
{
    public override string ToString() => "signed-in";
}

internal sealed class SystemsRule : Rule
{
    public override string ToString() => "systems";
}

internal sealed class CallersRule(IReadOnlyList<string> names) : Rule
{
    public bool Allows(Originator originator) => originator is { Kind: OriginatorKind.System, Name: { } name } && names.Contains(name, StringComparer.Ordinal);

    public override string ToString() => $"callers({string.Join(", ", names)})";
}

internal sealed class OwnerRule : Rule
{
    public override string ToString() => "owner";
}

/// <summary>A yes or no about the caller, asked with the checks of a real create.</summary>
/// <remarks>
/// <c>lookup</c>: The new row is below the row in question.<br/>
/// <c>input</c>, <c>values</c>: Or the input says which columns it has.
/// </remarks>
internal sealed class MayCreateRule(string table, string? lookup, Type? input, Func<object, object>? values) : Rule, IInputRule
{
    public string Table { get; } = table;

    public string? Lookup { get; } = lookup;

    public Type? Input { get; } = input;

    public Func<object, object>? Values { get; } = values;

    public override string ToString() => Lookup is null ? $"may-create({Table})" : $"may-create({Table}, {Lookup})";
}

internal sealed class WhereRule(IReadOnlyList<PathCondition> conditions) : Rule
{
    public IReadOnlyList<PathCondition> Conditions { get; } = conditions;

    internal override bool IsAboutCaller => false;

    public override string ToString() => $"where({string.Join(" and ", Conditions)})";
}

internal sealed class WhereRowRule(string table, Type input, Func<object, Guid> id, IReadOnlyList<PathCondition> conditions) : Rule, IInputRule
{
    public string Table { get; } = table;

    public Type? Input { get; } = input;

    public Func<object, Guid> Id { get; } = id;

    public IReadOnlyList<PathCondition> Conditions { get; } = conditions;

    internal override bool IsAboutCaller => false;

    public override string ToString() => $"where-row({Table}, {string.Join(" and ", Conditions)})";
}

/// <summary>A rule that reads the input of the operation or job.</summary>
internal interface IInputRule
{
    /// <summary>Null when it needs none.</summary>
    Type? Input { get; }
}

internal sealed class AllRule(IReadOnlyList<Rule> parts) : Rule
{
    public IReadOnlyList<Rule> Parts { get; } = parts;

    internal override bool IsAboutCaller => Parts.Any(part => part.IsAboutCaller);

    internal override IEnumerable<Rule> SelfAndParts() => Parts.SelectMany(part => part.SelfAndParts()).Prepend(this);

    public override string ToString() => $"all({string.Join(", ", Parts)})";
}

internal sealed class AnyRule(IReadOnlyList<Rule> parts) : Rule
{
    public IReadOnlyList<Rule> Parts { get; } = parts;

    internal override bool IsAboutCaller => Parts.All(part => part.IsAboutCaller);

    internal override IEnumerable<Rule> SelfAndParts() => Parts.SelectMany(part => part.SelfAndParts()).Prepend(this);

    public override string ToString() => $"any({string.Join(", ", Parts)})";
}

/// <summary>What an evaluator is asked about.</summary>
internal sealed record QuestionTarget(
    string? Table = null,
    Privilege Privilege = Privilege.None,
    Guid? RecordId = null,
    RowReference? Parent = null,
    string? ScopeKey = null,
    object? Input = null,
    IReadOnlyDictionary<string, object?>? Changes = null);
