using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Every permission decision. It hands the work to the classes for each kind of question, and measures and records it.</summary>
internal sealed partial class AccessControl(
    CallerReader callers, RuleReader rules, RowDecisions rows, CreateChecks creates, ChangeChecks changes, WriteRules write, Explainer explainer, AccessFacts facts, ContactCards cards, IRedactor redactor, ILogger<AccessControl> logger) : IAccessControl
{
    public async Task<Decision> DecideAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        using var measurement = request.Call.Timings.Measure(CallPart.Authorization);
        using var activity = Telemetry.Source.StartActivity("portaqor.authorize");
        activity?.SetTag("portaqor.environment", request.Call.Site.Environment.Name).SetTag("portaqor.site", request.Call.Site.Name);
        var caller = await callers.ReadAsync(request.Call.ForCheck(), request.MaxAge, cancellationToken);
        var decision = await DecideAsync(request, caller, cancellationToken);
        Record(request, caller, decision, activity);
        return decision;
    }

    public async Task<CheckedUpdate> CheckUpdateAsync(CallState call, DataRules rules, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        return await changes.UpdateAsync(call, rules, row, values, cancellationToken);
    }

    public async Task<bool> MayCreateAsync(CallState call, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        await MayCreateAsync(await write.CallerAsync(call, cancellationToken), table, values, cancellationToken);

    public async Task<bool> MayCreateAsync(Caller caller, string table, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        await creates.RefusalAsync(caller, table, values, cancellationToken) is null;

    public async Task CheckStampAsync(CallState call, DataRules rules, string table, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        var info = await write.TableAsync(call, table, cancellationToken);
        await write.ThrowIfStampDecidesAsync(rules, info, await write.CallerAsync(call, cancellationToken), cancellationToken);
    }

    public async Task<IReadOnlyList<CreateAnswer>> CheckCreatesAsync(CallState call, DataRules rules, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        return await creates.CheckAsync(call, rules, rows, cancellationToken);
    }

    public async Task<CheckedRow> CheckDeleteAsync(CallState call, DataRules rules, CheckedRow row, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        return await changes.DeleteAsync(call, rules, row, cancellationToken);
    }

    public async Task<CheckedLink> CheckLinkAsync(CallState call, DataRules rules, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        return await changes.LinkAsync(call, rules, row, relationship, otherId, cancellationToken);
    }

    public async Task<IReadOnlyList<ScopeAnswer>> DecideScopesAsync(CallState call, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, TimeSpan maxAge, string?[]? reasons, CancellationToken cancellationToken)
    {
        using var measurement = call.Timings.Measure(CallPart.Authorization);
        var answers = new ScopeResults(new ScopeAnswer[scopes.Count], reasons);
        var asked = Enumerable.Range(0, scopes.Count).Where(i => scopes[i].Scope.IsOn(call.Site) && scopes[i].Scope.Accepts(scopes[i].Key)).ToList();
        Caller caller;
        try
        {
            caller = await callers.ReadAsync(call.ForCheck(), maxAge, cancellationToken);
        }
        catch (PortaqorException exception) when (!CallerReader.IsRefusal(exception))
        {
            foreach (var i in asked) answers.Set(i, ScopeAnswer.Unknown, exception.Message);
            return answers.Values;
        }

        foreach (var group in asked.GroupBy(i => scopes[i].Scope))
        {
            try
            {
                await DecideGroupAsync(caller, scopes, group, answers, cancellationToken);
            }
            catch (PortaqorException exception) when (!CallerReader.IsRefusal(exception))
            {
                foreach (var i in group) answers.Set(i, ScopeAnswer.Unknown, exception.Message);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogScopeFailed(logger, group.Key.Name, redactor.Describe(exception));
                foreach (var i in group) answers.Set(i, ScopeAnswer.Refused, "The rule of the scope failed.");
            }
        }

        return answers.Values;
    }

    private async ValueTask DecideGroupAsync(Caller caller, IReadOnlyList<(ScopeDefinition Scope, ScopeKey Key)> scopes, IGrouping<ScopeDefinition, int> group, ScopeResults answers, CancellationToken cancellationToken)
    {
        if (group.Key.Data.Table is null)
        {
            foreach (var i in group)
            {
                var (answer, reason) = await DecideKeyAsync(caller, group.Key.Data, scopes[i].Key.Value, cancellationToken);
                answers.Set(i, answer, reason);
            }

            return;
        }

        var ids = group.ToDictionary(i => i, i => Guid.ParseExact(scopes[i].Key.Value, "D"));
        var why = answers.Reasons is null ? null : new Dictionary<Guid, string>();
        var visible = await rows.VisibleAsync(caller, group.Key.Data, [.. ids.Values.Distinct()], why, cancellationToken);
        foreach (var (i, id) in ids) answers.Set(i, visible.Contains(id) ? ScopeAnswer.Allowed : ScopeAnswer.Refused, why?.GetValueOrDefault(id));
    }

    private readonly record struct ScopeResults(ScopeAnswer[] Values, string?[]? Reasons)
    {
        public void Set(int index, ScopeAnswer answer, string? reason)
        {
            Values[index] = answer;
            if (Reasons is not null && answer is not ScopeAnswer.Allowed) Reasons[index] = reason;
        }
    }

    public void AccessChanged(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names)
    {
        try
        {
            facts.Changed(environment, table, id, names);
            cards.Changed(environment, table, id, names);
        }
        catch (Exception exception)
        {
            // The write has happened and must not look failed. Forgetting everything is always right.
            facts.ClearAll();
            cards.ForgetAll();
            LogClearFailed(logger, redactor.Describe(exception));
        }
    }

    public async Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, CancellationToken cancellationToken) =>
        (await ExplainedAsync(request, cancellationToken)).Lines;

    public async Task<IReadOnlyList<string>> ExplainOperationAsync(AccessRequest request, AccessRequest? notes, string notAsked, string? updates, CancellationToken cancellationToken)
    {
        var (lines, decision) = await ExplainedAsync(request, cancellationToken);
        var second = notes is null ? ((IReadOnlyList<string>?)null, (Decision?)null) : await ExplainedAsync(notes, cancellationToken);
        var all = lines.Concat(second.Item1 ?? []).ToList();
        if (decision.IsAllowed)
        {
            all[0] = (second.Item2, decision.Access) switch
            {
                ({ IsAllowed: false } refused, _) => $"{request.Rules.Label}: denied. The rule for notes refuses: {refused.Reason}",
                ({ Access: RowAccess.Refused empty }, _) => $"{request.Rules.Label}: allowed, but the list is empty. {empty.Reason}",
                (_, RowAccess.Refused) => all[0],
                _ => $"{request.Rules.Label}: allowed so far. Not asked: {notAsked}",
            };
        }

        if (decision.IsAllowed && updates is not null)
        {
            var caller = await write.CallerAsync(request.Call, cancellationToken);
            var table = await write.TableAsync(request.Call, updates, cancellationToken);
            if (await write.StampProblemAsync((notes ?? request).Rules, table, caller, cancellationToken) is { } problem)
            {
                // The handler of a file operation is known to write. Another one may, or may not.
                if (notes is not null) all[0] = $"{request.Rules.Label}: denied. {problem}";
                else all.Add($"An update of a row of '{updates}' is denied. {problem}");
            }
        }

        return all;
    }

    private async Task<(IReadOnlyList<string> Lines, Decision Decision)> ExplainedAsync(AccessRequest request, CancellationToken cancellationToken)
    {
        var caller = await callers.ReadAsync(request.Call.ForCheck(), request.MaxAge, cancellationToken);
        Decision decision;
        try
        {
            decision = await DecideAsync(request, caller, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { Code: var code } && DataverseProblem.IsActingRefused(code))
        {
            decision = Decision.Denied(new AuthorizationInfo(request.Rules.Rule.Description, caller.RoleNames), DataverseProblem.ActingRefused);
        }

        return (await explainer.ExplainAsync(request, caller, decision, cancellationToken), decision);
    }

    private async Task<Decision> DecideAsync(AccessRequest request, Caller caller, CancellationToken cancellationToken)
    {
        var authorization = new AuthorizationInfo(request.Rules.Rule.Description, caller.RoleNames);
        if (caller.Refusal is { } refusal) return Decision.Denied(authorization, refusal);
        try
        {
            return await DecideAsync(request, caller, authorization, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Denied)
        {
            // Dataverse refuses the application user or the user of the contact, for example for a lack of a privilege. That is no permission.
            return Decision.Denied(authorization, exception.Message);
        }
    }

    private async Task<Decision> DecideAsync(AccessRequest request, Caller caller, AuthorizationInfo authorization, CancellationToken cancellationToken)
    {
        var data = request.Rules;
        switch (data.Target)
        {
            case TargetKind.Record or TargetKind.FoundRecord:
                return await rows.RecordAsync(caller, request, authorization, cancellationToken);
            case TargetKind.List:
                var list = await rows.ListAsync(caller, request, authorization, cancellationToken);
                // An operation can show an empty page. A job without any row grant would be refused at its first attempt.
                return request.IsJob && list.Access is RowAccess.Refused empty ? Decision.Denied(authorization, empty.Reason) : list;
            case TargetKind.Create:
                var (access, reason) = await creates.DecideAsync(caller, request, cancellationToken);
                return access is null ? Decision.Denied(authorization, reason!) : Decision.Allowed(authorization, access);
            default:
                var question = new RuleQuestion { Caller = caller, Rule = data.Rule, Kind = TargetKind.None, ScopeKey = request.ScopeKey, Input = request.Input, IsOwner = request.IsOwner };
                var answer = await rules.AskAsync(question, cancellationToken);
                if (!answer.IsNothing) return Decision.Allowed(authorization);
                question.Evaluations.ThrowIfOutage();
                return Decision.Denied(authorization, answer.Reason!);
        }
    }

    private async Task<(ScopeAnswer Answer, string? Reason)> DecideKeyAsync(Caller caller, DataRules data, string key, CancellationToken cancellationToken)
    {
        var question = new RuleQuestion { Caller = caller, Rule = data.Rule, Kind = TargetKind.None, ScopeKey = key };
        var answer = await rules.AskAsync(question, cancellationToken);
        if (!answer.IsNothing) return (ScopeAnswer.Allowed, null);
        return question.Evaluations.Outage is { } outage ? (ScopeAnswer.Unknown, outage.Message) : (ScopeAnswer.Refused, answer.Reason);
    }

    /// <summary>Rule, version of the site's permissions, outcome and age of the facts, for every decision.</summary>
    private void Record(AccessRequest request, Caller caller, Decision decision, Activity? activity)
    {
        var rule = decision.Authorization.Rule;
        var version = caller.Model?.Version ?? "none";
        var outcome = decision.IsAllowed ? "allowed" : "denied";
        activity?.SetTag("portaqor.work", request.Rules.Label).SetTag("portaqor.rule", rule).SetTag("portaqor.rule_version", version)
            .SetTag("portaqor.outcome", outcome).SetTag("portaqor.facts_age_ms", (long)caller.Age.TotalMilliseconds);
        var level = !decision.IsAllowed || request.Call.IsDetailed ? LogLevel.Information : LogLevel.Debug;
        if (logger.IsEnabled(level)) LogDecision(logger, level, request.Rules.Label, outcome, rule, version, (long)caller.Age.TotalMilliseconds, decision.Reason ?? "");
    }

    [LoggerMessage(Message = "{Registration} {Outcome} by {Rule}, permissions {Version}, facts {Age} ms old. {Reason}")]
    private static partial void LogDecision(ILogger logger, LogLevel level, string registration, string outcome, string rule, string version, long age, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "The scope {Scope} counts as refused: {Reason}")]
    private static partial void LogScopeFailed(ILogger logger, string scope, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Clearing cached permissions failed, so all of them were cleared: {Reason}")]
    private static partial void LogClearFailed(ILogger logger, string reason);
}

/// <summary>Makes <see cref="PortaqorContext.Access"/> and <see cref="PortaqorContext.Contacts"/>.</summary>
internal sealed class AccessCacheFactory(AccessFacts facts, ContactCards cards) : IAccessCacheFactory
{
    public IAccessCache Create(CallState call) => new AccessCache(facts, cards, call.Site.Environment);

    public IContacts CreateContacts(CallState call) => new Contacts(cards, call);

    private sealed class Contacts(ContactCards cards, CallState call) : IContacts
    {
        public Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken) => cards.DescribeAsync(call, ids, null, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(IEnumerable<Guid> ids, TimeSpan maxAge, CancellationToken cancellationToken) =>
            cards.DescribeAsync(call, ids, maxAge, cancellationToken);
    }

    private sealed class AccessCache(AccessFacts facts, ContactCards cards, EnvironmentRuntime environment) : IAccessCache
    {
        public ValueTask ClearContactAsync(Guid contactId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (contactId == Guid.Empty) throw new ArgumentException("An empty ID is no contact.", nameof(contactId));
            // The signal would do it a moment later, and the handler can ask for the contact next.
            cards.Forget(environment, contactId);
            facts.ClearContact(environment, contactId);
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearSiteAsync(string site, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var known = environment.Sites.FirstOrDefault(known => known.Name == site) ?? throw new ArgumentException($"The environment '{environment.Name}' has no site '{site}'.", nameof(site));
            facts.ClearSite(known);
            return ValueTask.CompletedTask;
        }
    }
}
