using Portaqor.Definitions;

namespace Portaqor.Threshold;

internal sealed partial class RuleReader
{
    /// <summary>Evaluate one built-in rule for the whole request, independently of the branches used to select a Dataverse user.</summary>
    private async ValueTask<(RuleAdvice? Advice, string? Fault)> AdviceAsync(Rule rule, RuleQuestion question, string? key, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        if (caller is not { ContactId: { } contact, Model: { } site, Refusal: null }) return (null, "Only an active contact can ask for advice.");
        var label = rule.ToString()!;
        if (rule is RolesRule roles)
        {
            if (roles.Names.Any(name => site.RepeatedNames.Contains(name.Trim().ToUpperInvariant()))) return (null, "A web role name is ambiguous.");
            if (site.Roles.Values.Any(role => role.IsActive && role.IsUnreadable && roles.Names.Contains(role.Name))) return (null, "A web role cannot be checked.");
            var role = await AskAsync(rule, Privilege.None, question, cancellationToken);
            return (new RuleAdvice(label, role.IsNothing ? AdviceOutcome.InsufficientRights : AdviceOutcome.Allowed, Privilege.None, role.Reason), null);
        }

        if (question.Table is not { } table || key is null)
            return (null, "The table for the checked rule is missing.");
        if (rule is BaselineRule)
        {
            if (site.Refusal is { } refusal) return (null, refusal);
            if (caller.IsEnhanced && MappedUserDirectory.Find(site, contact, caller.Contact).User is null)
                return (null, "The contact has no mapped user for the baseline check.");
            if (await UnsupportedAsync(site, table, cancellationToken) is { } fault) return (null, fault);
            if (question.Under is { } under && await UnsupportedAsync(site, under.Table, cancellationToken) is { } parentFault) return (null, parentFault);
        }

        // Keep this decision's overflow signal. A union with a partial rule must never look like a complete list.
        var preview = question with { Rule = rule, Baseline = BaselineAs.Filtered };
        var outcome = AdviceOutcome.Allowed;
        RuleAdvice? denied = null;
        HashSet<string>? checkedFilters = null;
        // Even after the first missing right, check the others. An unsupported check must never look like a lack of rights.
        foreach (var privilege in question.Under is null ? Each : Each.Append(ParentAppend))
        {
            if (privilege != ParentAppend && !question.Privileges.HasFlag(privilege)) continue;
            var right = privilege == ParentAppend ? Privilege.Append : privilege;
            var answer = await AskAsync(rule, privilege, preview, cancellationToken);
            if (answer.IsRefusal && !answer.MissingRight) return (null, answer.Reason);

            if (answer.IsNothing)
            {
                denied ??= new RuleAdvice(label, AdviceOutcome.InsufficientRights, right, answer.Reason);
                continue;
            }

            if (question is { Kind: TargetKind.Record, RecordId: { } id, Changes: null })
            {
                // Identical filters on this row have the same outcome. A refusal already names the first missing right.
                if (!(checkedFilters ??= new(StringComparer.Ordinal)).Add(answer.Where.Key)) continue;
                var predicate = RowPredicate.AllOf(RowPredicate.Equal(key, id), answer.Where);
                var (where, why) = await planner.FitAsync(caller.Environment, table, predicate, 0, 0, caller.Purpose, cancellationToken);
                if (why is not null) return (null, why);
                var ids = where is RowPredicate.NoRow ? [] : await application.FindIdsAsync(caller.Environment, table, where, 1, caller.Purpose, cancellationToken);
                if (ids is null) return (null, "The row check gave no definite answer.");
                if (!ids.Contains(id)) denied ??= new RuleAdvice(label, AdviceOutcome.InsufficientRights, right, "No row with this ID fits the rule.");
            }
            else if (answer.Where is not RowPredicate.EveryRow) outcome = AdviceOutcome.Conditional;
        }

        return (denied ?? new RuleAdvice(label, outcome, Privilege.None, null), null);
    }

    // Baseline ignores malformed permissions. For advice that could turn an unreadable rule into an overridable lack of rights.
    private async ValueTask<string?> UnsupportedAsync(SiteModel site, string table, CancellationToken cancellationToken)
    {
        foreach (var permission in site.Permissions.Values.Where(p => p.IsActive && (p.Table == table || p.Table.Length == 0)))
        {
            if ((permission.Fault ?? SiteModelReader.Chain(site, permission)) is { } problem) return problem;
            for (var current = permission; ; current = site.Permissions[current.Parent!.Value])
            {
                if (current.Roles.Any(id => site.Roles.GetValueOrDefault(id) is null or { IsActive: true, IsUnreadable: true }))
                    return "A web role of a table permission cannot be checked.";
                if (current.Scope is PermissionScope.Custom && (site.Site.Model is not Configuration.PermissionModel.Enhanced || current.QueryColumns is null || current.QueryJoins))
                    return "A Custom table permission cannot be checked.";
                if (current.Scope is PermissionScope.Contact or PermissionScope.Account or PermissionScope.Parent &&
                    (await baseline.SourcesAsync(site, current, cancellationToken)).Count == 0) return "A table permission relationship cannot be checked.";
                if (current.Scope is not PermissionScope.Parent) break;
            }
        }

        return null;
    }
}
