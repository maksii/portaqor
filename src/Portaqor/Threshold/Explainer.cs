using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Says in plain words why something is allowed or refused. It asks for every permission and every step of a path separately, so it is only for
/// developers and tests. It names tables, permissions and numbers of rows, and never a value of a row.
/// </summary>
internal sealed class Explainer(RuleReader rules, AccessFacts facts, BaselineCompiler baseline, RecordFilters filters, QueryPlanner planner, IApplicationConnection application, ITableCatalog catalog, TimeProvider time)
{
    public async Task<IReadOnlyList<string>> ExplainAsync(AccessRequest request, Caller caller, Decision decision, CancellationToken cancellationToken)
    {
        var data = request.Rules;
        var lines = new List<string>
        {
            decision switch
            {
                { IsAllowed: false } => $"{data.Label}: denied. {decision.Reason}",
                { Access: RowAccess.Refused refused } => $"{data.Label}: allowed, but the list is empty. {refused.Reason}",
                _ => $"{data.Label}: allowed.",
            },
            Who(caller),
        };
        if (caller.Refusal is not null) return lines;
        if (caller.Model is { } model) ExplainRoles(lines, caller, model, data);

        var question = new RuleQuestion
        {
            Caller = caller,
            Rule = data.Rule,
            Kind = data.Target,
            Table = data.Table,
            RecordId = data.Target is TargetKind.Record ? request.RecordId : null,
            ScopeKey = request.ScopeKey,
            Input = request.Input,
            IsOwner = request.IsOwner,
            ForPath = data.ForPath,
        };
        var privileges = data.Table is null ? [Privilege.None]
            : Enum.GetValues<Privilege>().Where(privilege => privilege is not Privilege.None && data.Required.HasFlag(privilege) && !(data.Target is TargetKind.Create && privilege is Privilege.Read)).ToList();
        foreach (var privilege in privileges)
        {
            if (data.Table is not null) lines.Add($"{privilege} on '{data.Table}':");
            await RuleAsync(lines, 1, data.Rule, question with { Privileges = privilege, Evaluations = new Evaluations() }, cancellationToken);
        }

        return lines;
    }

    private static void ExplainRoles(List<string> lines, Caller caller, SiteModel model, DataRules data)
    {
        lines.Add($"Web roles that count: {(caller.RoleNames.Count == 0 ? "none" : string.Join(", ", caller.RoleNames))}. Account of the contact: {(caller.Contact.ParentAccount is null ? "none" : "found")}.");
        if (caller.IsEnhanced && data.Rule.Contains<BaselineRule>())
        {
            var (_, _, reason) = MappedUserDirectory.Find(model, caller.ContactId!.Value, caller.Contact);
            if (reason is not null) lines.Add($"No mapped user: {reason}");
            else lines.Add(caller.ActsAsUser
                ? "The mapped user was found. The site acts as this user (ActAs: PortalUser): single rows, lists and writes are asked as this user, so Dataverse applies its privileges, record filters and column security, and the table permissions below must allow as well. A list that mixes the baseline with other rules or requires more than Read, and events, are asked as the application with the record filters."
                : "The mapped user was found. The application asks (ActAs: Application): the table permissions below and the record filters that the portal stored for this user must both allow.");
        }
    }

    private static string Who(Caller caller) => caller.Call.Originator.Kind switch
    {
        OriginatorKind.Contact when caller.Refusal is { } refusal => $"The contact on the site '{caller.Site.Name}' has no access at all: {refusal}",
        OriginatorKind.Contact => $"The caller is an active contact on the site '{caller.Site.Name}', which uses the {caller.Site.Model} permission model.",
        OriginatorKind.Visitor => "The caller is a visitor. Only evaluators of the consumer can allow something.",
        _ => $"The caller is {OriginatorText.Of(caller.Call)}.",
    };

    private async Task RuleAsync(List<string> lines, int depth, Rule rule, RuleQuestion question, CancellationToken cancellationToken)
    {
        switch (rule)
        {
            case AllRule or AnyRule:
                Add(lines, depth, rule is AllRule ? "All of these must allow it:" : "One of these must allow it:");
                foreach (var part in rule is AllRule all ? all.Parts : ((AnyRule)rule).Parts) await RuleAsync(lines, depth + 1, part, question, cancellationToken);
                break;
            case BaselineRule when question.Caller is { ContactId: not null, Model: { Refusal: null } } && question.Table is not null:
                await BaselineAsync(lines, depth, question, cancellationToken);
                break;
            case PathRule path when question.Caller.ContactId is not null && question.Table is not null:
                await PathAsync(lines, depth, path, question, cancellationToken);
                break;
            default:
                var answer = await rules.AskAsync(question with { Rule = rule }, cancellationToken);
                Add(lines, depth, answer.IsNothing ? $"{rule}: no. {answer.Reason}" : $"{rule}: yes{(answer.Where is RowPredicate.EveryRow ? "" : ", for some rows")}.");
                break;
        }
    }

    private async Task BaselineAsync(List<string> lines, int depth, RuleQuestion question, CancellationToken cancellationToken)
    {
        var (caller, site, table) = (question.Caller, question.Caller.Model!, question.Table!);
        var permissions = site.Permissions.Values.Where(permission => permission.Table == table).OrderBy(permission => permission.Name, StringComparer.Ordinal).ToList();
        Add(lines, depth, permissions.Count == 0 ? $"baseline: the site has no table permission for '{table}'." : $"baseline: {permissions.Count} table permissions for '{table}':");
        foreach (var permission in permissions)
        {
            var label = $"'{permission.Name}' ({permission.Scope})";
            var (chain, reason) = BaselineCompiler.Chain(site, permission, caller.Roles);
            if (!permission.Counts || chain is null) Add(lines, depth + 1, $"{label}: no. {reason}");
            else if (!permission.Privileges.HasFlag(question.Privileges)) Add(lines, depth + 1, $"{label}: no. It does not give {question.Privileges}.");
            else if (chain[^1].Scope is PermissionScope.Custom && !caller.IsEnhanced) Add(lines, depth + 1, $"{label}: no. Custom access needs enhanced authorization.");
            else
            {
                var user = caller.IsEnhanced ? MappedUserDirectory.Find(site, caller.ContactId!.Value, caller.Contact).User?.Id : null;
                var (rows, fault) = await baseline.OneAsync(site, chain, caller.ContactId!.Value, caller.Contact.ParentAccount, user, cancellationToken);
                Add(lines, depth + 1, fault is null ? $"{label}: {await FitsAsync(question, rows, cancellationToken)}" : $"{label}: no. {fault}");
            }
        }

        if (caller.IsEnhanced) await RecordFilterAsync(lines, depth + 1, question, cancellationToken);
    }

    /// <summary>What the security roles that Power Pages generated add, one line for each privilege.</summary>
    private async Task RecordFilterAsync(List<string> lines, int depth, RuleQuestion question, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        var asked = Enum.GetValues<Privilege>().Where(privilege => privilege is not Privilege.None && question.Privileges.HasFlag(privilege));
        foreach (var privilege in asked.SelectMany(RuleReader.FiltersFor).Distinct())
        {
            var label = $"record filter for {privilege}";
            if (await catalog.FindAsync(caller.Environment, question.Table!, cancellationToken) is not { } table) Add(lines, depth, $"{label}: no. The table does not exist.");
            else
            {
                var (where, why, _) = await filters.ForAsync(caller, table, privilege, RuleReader.EverythingCounts(caller, table.Name, privilege), cancellationToken);
                Add(lines, depth, why is null ? $"{label}: {await FitsAsync(question, where, cancellationToken)}" : $"{label}: no. {why}");
            }
        }
    }

    private async Task PathAsync(List<string> lines, int depth, PathRule rule, RuleQuestion question, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        var (path, problems) = await facts.PathAsync(caller.Environment, rule.Name, cancellationToken);
        if (path is null)
        {
            Add(lines, depth, $"{rule}: no. {string.Join(' ', problems)}");
            return;
        }

        var privilege = question.ForPath(question.Privileges);
        if (path.Target.Name != question.Table || !path.Allows.HasFlag(privilege))
        {
            Add(lines, depth, $"{rule}: no. It gives {path.Allows} on '{path.Target.Name}'.");
            return;
        }

        Add(lines, depth, $"{rule}, beginning at the contact:");
        IReadOnlyCollection<Guid> ids = [caller.ContactId!.Value];
        for (var i = 0; i < path.Levels.Count; i++)
        {
            var level = path.Levels[i];
            var step = $"step {i + 1}, {level.Text}:";
            if (question.Kind is TargetKind.Create && i == path.Levels.Count - 1)
            {
                Add(lines, depth + 1, $"{step} a new row must be linked to one of these rows{(level.Where.Count == 0 ? "" : $" and fulfil {string.Join(" and ", level.Where.Select(condition => condition.Text))}")}.");
                return;
            }

            var where = level.Link.Where(PathReader.In(level.Link.Up, ids));
            var found = await FindAsync(caller, level.Link.Own.Name, where, cancellationToken);
            if (found is { Count: 0 })
            {
                Add(lines, depth + 1, $"{step} no. No row is linked to the rows of the step before.");
                return;
            }

            foreach (var condition in level.Where)
            {
                where = RowPredicate.AllOf(where, condition.At(time.GetUtcNow()));
                found = await FindAsync(caller, level.Link.Own.Name, where, cancellationToken);
                if (found is not { Count: 0 }) continue;
                Add(lines, depth + 1, $"{step} no. Rows are linked, but the condition \"{condition.Text}\" leaves none of them.");
                return;
            }

            var count = found?.Count ?? 0;
            if (found is not null && level.Hierarchy is not null) found = await application.FindWithDescendantsAsync(caller.Environment, level.Link.Own.Name, found, PathReader.MostIds, caller.Purpose, cancellationToken);
            if (found is null)
            {
                Add(lines, depth + 1, $"{step} more than {PathReader.MostIds} rows. They cannot be followed one by one.");
                return;
            }

            Add(lines, depth + 1, $"{step} {Rows(count)}{(level.Hierarchy is null ? "" : $", {Rows(found.Count)} with those below")}.");
            ids = found;
        }

        if (question.RecordId is { } id) Add(lines, depth + 1, ids.Contains(id) ? "The row is among them." : "The row is not among them.");
    }

    /// <summary>Whether a permission that counts for the contact reaches the row in question.</summary>
    private async Task<string> FitsAsync(RuleQuestion question, RowPredicate where, CancellationToken cancellationToken)
    {
        if (where is RowPredicate.NoRow) return "no. Its relationship does not exist, or the contact has no account.";
        if (question.RecordId is not { } id) return where is RowPredicate.EveryRow ? "yes, every row." : question.Kind is TargetKind.Create ? "yes, for a row that is linked as it says." : "yes, the rows that are linked as it says.";
        if (await catalog.FindAsync(question.Caller.Environment, question.Table!, cancellationToken) is not { } table) return "no. The table does not exist.";
        return await FindAsync(question.Caller, table.Name, RowPredicate.AllOf(RowPredicate.Equal(table.PrimaryKey, id), where), cancellationToken) is { Count: 1 } ? "yes." : "no. The row is not linked as it says, or it does not exist.";
    }

    /// <summary>Null when there are too many.</summary>
    private async Task<IReadOnlyList<Guid>?> FindAsync(Caller caller, string table, RowPredicate where, CancellationToken cancellationToken)
    {
        (where, var refusal) = await planner.FitAsync(caller.Environment, table, where, 0, 0, caller.Purpose, cancellationToken);
        return refusal is null ? await application.FindIdsAsync(caller.Environment, table, where, PathReader.MostIds, caller.Purpose, cancellationToken) : null;
    }

    private static string Rows(int count) => count == 1 ? "1 row" : $"{count} rows";

    private static void Add(List<string> lines, int depth, string line) => lines.Add(new string(' ', depth * 2) + line);
}
