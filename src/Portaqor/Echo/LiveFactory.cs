using Microsoft.AspNetCore.DataProtection;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <inheritdoc cref="ILiveFactory"/>
internal sealed class LiveFactory(
    Registrations registrations, PortaqorSettings settings, IAccessControl access, IEventPublisher events, IDatabase database, WorkUnits units,
    IDataProtectionProvider protection, CallerReader callers) : ILiveFactory
{
    public ILive CreateLive(CallState call)
    {
        var scopes = ScopesOf(call);
        return new Live(call, registrations, scopes, events)
        {
            Presence = new LivePresence(call, scopes, access, database, protection, callers),
            Conversations = new ConversationControl(call, scopes, database),
        };
    }

    public ISharedState CreateState(CallState call) => new SharedState(call, registrations, ScopesOf(call), database, units);

    private CallScopes ScopesOf(CallState call) => new(call, registrations, access, call.Definition?.MaxDecisionAge ?? settings.MaxDecisionAge);
}

/// <summary>What a handler may do with a scope.</summary>
internal sealed class CallScopes(CallState call, Registrations registrations, IAccessControl access, TimeSpan maxAge)
{
    public ScopeDefinition Find(string name) =>
        registrations.Scopes.GetValueOrDefault(name) ?? throw new InvalidOperationException($"The scope '{name}' is not registered.");

    /// <summary>The same contact and role check as for a scoped audience on a stream.</summary>
    public async Task<IReadOnlyList<string>> RolesAsync(ScopeDefinition? scope, CancellationToken cancellationToken)
    {
        if (call.Originator.Kind != OriginatorKind.Contact) return [];
        var answer = await access.DecideAsync(new AccessRequest { Call = call, Rules = TopicQuestions.SignedIn, MaxAge = scope is null ? maxAge : AgeOf(scope) }, cancellationToken);
        if (!answer.IsAllowed) throw new PortaqorException(ErrorCode.Denied, "This contact cannot receive shared state.");
        return answer.Authorization.Roles;
    }

    /// <summary>Sites of the call on which the scope exists.</summary>
    public IReadOnlyList<SiteRuntime> Sites(ScopeDefinition scope)
    {
        List<SiteRuntime> sites = [.. call.Sites.Where(scope.IsOn)];
        return sites.Count > 0 ? sites : throw new InvalidOperationException($"The scope '{scope.Name}' does not exist on {string.Join(", ", call.Sites)}.");
    }

    public TimeSpan AgeOf(ScopeDefinition scope) =>
        scope.MaxDecisionAge is { } limit && limit < maxAge ? limit : maxAge;

    public static void CheckKey(ScopeDefinition scope, ScopeKey key)
    {
        if (!scope.Accepts(key)) throw new PortaqorException(ErrorCode.Invalid, $"The scope '{scope.Name}' needs the ID of a row as key.");
    }

    /// <summary>
    /// A contact or visitor reaches only keys that the rule of the scope allows, so a handler cannot be led to another record by an ID in its
    /// input. The row of the call needs no second question only when that rule has passed already, see <see cref="HasPassed"/>.
    /// </summary>
    public async Task AllowAsync(ScopeDefinition scope, ScopeKey key, CancellationToken cancellationToken)
    {
        await call.Gate.PassAsync(cancellationToken);
        if (call.Originator.Kind is OriginatorKind.System or OriginatorKind.Schedule) return;
        if (call.Row is { } row && row.Table == scope.Data.Table && row.Id.ToString("D") == key.Value && HasPassed(scope)) return;
        var age = AgeOf(scope);
        switch ((await access.DecideScopesAsync(call, [(scope, key)], age, null, cancellationToken))[0])
        {
            case ScopeAnswer.Allowed:
                return;
            case ScopeAnswer.Unknown:
                throw new PortaqorException(ErrorCode.Unavailable, $"The rule of the scope '{scope.Name}' cannot be checked now.");
            default:
                throw new PortaqorException(ErrorCode.Denied, $"The rule of the scope '{scope.Name}' does not allow this key.");
        }
    }

    /// <summary>
    /// Whether the decision about the call was the same question as the one of the scope: the same rule, with all the privileges of the scope, for a
    /// signed-in contact. A public rule does not count, because it runs only at the start of a job and a visitor passes no scope through it. The rule
    /// keeps the exemption also when the handler has deleted the row meanwhile.
    /// </summary>
    private bool HasPassed(ScopeDefinition scope) =>
        call.Originator.Kind is OriginatorKind.Contact && call.Definition is CallDefinition { Public: null, Data: var checkedFor }
        && (scope.MaxDecisionAge is null || maxAge <= scope.MaxDecisionAge)
        && checkedFor.RecordAge(maxAge) <= scope.Data.RecordAge(maxAge)
        && (checkedFor.Required & scope.Data.Required) == scope.Data.Required && IsSameRule(checkedFor.Rule, scope.Data.Rule);

    /// <summary>A custom rule is never the same: its answer can depend on the input, which a scope does not have.</summary>
    private static bool IsSameRule(Rule first, Rule second) => (first, second) switch
    {
        (BaselineRule, BaselineRule) or (SignedInRule, SignedInRule) => true,
        (PathRule one, PathRule other) => one.Name == other.Name,
        (WhereRule one, WhereRule other) => one.Conditions.Count == other.Conditions.Count
            && one.Conditions.Zip(other.Conditions).All(pair => SameCondition(pair.First, pair.Second)),
        (MayCreateRule { Values: null } one, MayCreateRule { Values: null } other) => (one.Table, one.Lookup) == (other.Table, other.Lookup),
        (RolesRule one, RolesRule other) => one.Names.ToHashSet(StringComparer.Ordinal).SetEquals(other.Names),
        (AllRule one, AllRule other) => AreSameRules(one.Parts, other.Parts),
        (AnyRule one, AnyRule other) => AreSameRules(one.Parts, other.Parts),
        _ => false,
    };

    // The text of a condition is for display. A string value can itself look like several conditions.
    private static bool SameCondition(PathCondition first, PathCondition second) =>
        first.Column == second.Column && first.Alternatives.Count == second.Alternatives.Count
        && first.Alternatives.Zip(second.Alternatives).All(pair => pair.First.Operator == pair.Second.Operator
            && pair.First.Values.SequenceEqual(pair.Second.Values));

    private static bool AreSameRules(IReadOnlyList<Rule> first, IReadOnlyList<Rule> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => IsSameRule(pair.First, pair.Second));
}
