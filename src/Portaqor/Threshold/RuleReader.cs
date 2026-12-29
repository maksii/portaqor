using Portaqor.Definitions;
using Portaqor.Tether;
using static Portaqor.Threshold.RuleAnswer;

namespace Portaqor.Threshold;

/// <summary>Translates a rule into the rows that it allows to a caller.</summary>
internal sealed partial class RuleReader(
    AccessFacts facts, BaselineCompiler baseline, RecordFilters filters, EvaluatorRunner evaluators, ITableCatalog catalog, TimeProvider time,
    QueryPlanner planner, IApplicationConnection application, Func<CreateChecks> creates)
{
    /// <summary>
    /// Stands for Append on the parent of a new row, written as a predicate about the new row. Never leaves this class. An access path is asked for
    /// Create instead, because that already means "below an allowed parent".
    /// </summary>
    private const Privilege ParentAppend = (Privilege)int.MinValue;

    private static readonly Privilege[] Each = [Privilege.Read, Privilege.Create, Privilege.Write, Privilege.Delete, Privilege.Append, Privilege.AppendTo];

    /// <summary>
    /// The ways in which the rule can allow rows. It is one, as the application, except for a contact on a site that acts as the user of the contact
    /// and a rule that names the baseline: then first what the rest of the rule allows without it, as the application, and then what the baseline allows, as the
    /// user of the contact. A rule has only "all" and "any", so the two together are the whole rule. No way: <see cref="RuleWays.Refused"/> says why.
    /// </summary>
    public async ValueTask<RuleWays> WaysAsync(RuleQuestion question, CancellationToken cancellationToken)
    {
        if (!ActsForContact(question))
        {
            var answer = await AskAsync(question, cancellationToken);
            return answer.IsNothing ? new([], answer) : new([RowWay.Application(answer.Where)], answer);
        }

        var rest = await AskAsync(question with { Baseline = BaselineAs.Nothing }, cancellationToken);
        var ways = new List<RowWay>(2);
        if (!rest.IsNothing) ways.Add(RowWay.Application(rest.Where));
        if (rest.Where is RowPredicate.EveryRow) return new(ways, rest);

        var caller = question.Caller;
        var (_, user, reason) = MappedUserDirectory.Find(caller.Model!, caller.ContactId!.Value, caller.Contact);
        if (user is null) return new(ways, Refuse(reason!));
        var beside = await AskAsync(question with { Baseline = BaselineAs.Everything }, cancellationToken);
        if (beside.IsNothing) return new(ways, beside);
        var own = await AskAsync(question with { Rule = Rule.Baseline(), Baseline = BaselineAs.Permissions }, cancellationToken);
        if (own.IsNothing) return new(ways, own);
        ways.Add(new RowWay(user, own.Where, beside.Where));
        return new(ways, own);
    }

    /// <summary>Whether the baseline of this question is asked as the user of the contact.</summary>
    public static bool ActsForContact(RuleQuestion question) =>
        question is { Table: not null, Caller: { ActsAsUser: true, ContactId: not null, Refusal: null, Model.Refusal: null } } && question.Privileges is not Privilege.None
        && question.Rule.Contains<BaselineRule>();

    /// <summary>
    /// The rule is asked once for each privilege and all answers must hold. Asked together, one permission could give the rows and another one the
    /// right to change them.
    /// </summary>
    public async ValueTask<RuleAnswer> AskAsync(RuleQuestion question, CancellationToken cancellationToken)
    {
        if (question.Caller.Refusal is { } refusal) return Refuse(refusal);
        if (question.Table is null) return await AskAsync(question.Rule, Privilege.None, question, cancellationToken);
        if (question.Privileges is Privilege.None) return Refuse("No privilege is named for the row.");
        if ((question.Privileges & ~DataRules.KnownPrivileges) != 0) return Refuse("An unknown privilege is named for the row.");
        var rows = new List<RowPredicate>(4);
        foreach (var privilege in Each)
        {
            if (!question.Privileges.HasFlag(privilege)) continue;
            var answer = await AskAsync(question.Rule, privilege, question, cancellationToken);
            // Another branch may allow only a subset, even an empty one. Never return that as a complete list.
            if (question is { Kind: TargetKind.List, Evaluations.Overflow: { } overflow } && answer.Where is not RowPredicate.EveryRow) return Refuse(overflow);
            if (answer.IsNothing) return answer;
            rows.Add(answer.Where);
        }

        if (question.Under is not null)
        {
            var answer = await AskAsync(question.Rule, ParentAppend, question, cancellationToken);
            if (answer.IsNothing) return answer;
            rows.Add(answer.Where);
        }

        return Rows(RowPredicate.AllOf(rows), "No row can have all the privileges at once.");
    }

    private ValueTask<RuleAnswer> AskAsync(Rule rule, Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        return rule switch
        {
            BaselineRule => BaselineAsync(privilege, question, cancellationToken),
            PathRule path => PathAsync(path, privilege is ParentAppend ? Privilege.Create : question.ForPath(privilege), question, cancellationToken),
            CustomRule custom => CustomAsync(custom, privilege, question, cancellationToken),
            MayCreateRule create => MayCreateAsync(create, question, cancellationToken),
            WhereRule where => WhereAsync(where, question, cancellationToken),
            WhereRowRule where => WhereRowAsync(where, question, cancellationToken),
            RolesRule roles => new(caller.Model is { } model && roles.Names.Any(name => model.HasRole(caller.Roles, name)) ? Yes : Refuse($"The caller has none of the web roles {string.Join(", ", roles.Names)}.")),
            SignedInRule => new(caller.ContactId is not null ? Yes : Refuse("Nobody is signed in.")),
            SystemsRule => new(caller.IsSystem ? Yes : Refuse("The caller is neither a system nor a schedule.")),
            CallersRule callers => new(callers.Allows(caller.Call.Originator) ? Yes : Refuse("The calling system is not on the allowed list.")),
            OwnerRule => new(question.IsOwner ? Yes : Refuse("The caller does not own the job.")),
            AllRule all => AllAsync(all, privilege, question, cancellationToken),
            AnyRule any => AnyAsync(any, privilege, question, cancellationToken),
            _ => new(Refuse($"The rule {rule} is unknown.")),
        };
    }

    private async ValueTask<RuleAnswer> AllAsync(AllRule rule, Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        var rows = new List<RowPredicate>(rule.Parts.Count);
        foreach (var part in rule.Parts)
        {
            var answer = await AskAsync(part, privilege, question, cancellationToken);
            // The first "no" ends it.
            if (answer.IsNothing) return answer;
            rows.Add(answer.Where);
        }

        return Rows(RowPredicate.AllOf(rows), "The parts of the rule have no row in common.");
    }

    private async ValueTask<RuleAnswer> AnyAsync(AnyRule rule, Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        var rows = new List<RowPredicate>(rule.Parts.Count);
        var reasons = new List<string>();
        var mayAsk = false;
        foreach (var part in rule.Parts)
        {
            var answer = await AskAsync(part, privilege, question, cancellationToken);
            if (answer.Where is RowPredicate.EveryRow) return Yes;
            mayAsk |= !answer.IsRefusal;
            rows.Add(answer.Where);
            if (answer.Reason is { } reason) reasons.Add(reason);
        }

        var why = string.Join(' ', reasons);
        return mayAsk ? Rows(RowPredicate.AnyOf(rows), why) : Refuse(why);
    }

    private async ValueTask<RuleAnswer> BaselineAsync(Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        if (caller is not { ContactId: { } contactId, Model: { } site } || question.Table is not { } table) return Refuse("Only a signed-in contact has table permissions.");
        if (question.Baseline is BaselineAs.Nothing) return Refuse("The rest of the rule does not allow it.");
        if (question.Baseline is BaselineAs.Everything) return Yes;
        if (site.Refusal is { } refusal) return Refuse(refusal);
        if (caller.IsEnhanced && site.TooWideTables.TryGetValue(table, out var permission))
            return Refuse($"The query of the Custom permission '{permission}' joins other tables, so the permissions of '{table}' are refused.");
        var user = caller.IsEnhanced ? MappedUserDirectory.Find(site, contactId, caller.Contact).User?.Id : null;
        if (privilege is ParentAppend)
        {
            var under = question.Under!;
            if (await catalog.FindAsync(caller.Environment, under.Table, cancellationToken) is not { } parent) return Refuse($"The table '{under.Table}' does not exist.");
            var allowed = await PortalAsync(question, parent, Privilege.Append, user, cancellationToken);
            // With enhanced authorization the record of a new note needs both append rights.
            if (caller.IsEnhanced && table == DataRules.Notes && !allowed.IsNothing)
            {
                var appended = await PortalAsync(question, parent, Privilege.AppendTo, user, cancellationToken);
                if (appended.IsNothing) return appended;
                allowed = Rows(RowPredicate.AllOf(allowed.Where, appended.Where), appended.Reason ?? allowed.Reason ?? "");
            }

            return allowed.IsNothing ? allowed : Rows(RowPredicate.Related(parent.Name, parent.PrimaryKey, under.Column, allowed.Where), allowed.Reason ?? "");
        }

        if (await catalog.FindAsync(caller.Environment, table, cancellationToken) is not { } own) return Refuse($"The table '{table}' does not exist.");
        var rows = await PortalAsync(question, own, privilege, user, cancellationToken);
        // As measured: with enhanced authorization a new note needs both append rights on itself too. With standard authorization it is a child row
        // like any other.
        if (caller.IsEnhanced && table == DataRules.Notes && privilege is Privilege.Create)
        {
            foreach (var both in (Privilege[])[Privilege.Append, Privilege.AppendTo])
            {
                if (rows.IsNothing) break;
                var appended = await PortalAsync(question, own, both, user, cancellationToken);
                if (appended.IsNothing) return appended;
                rows = Rows(RowPredicate.AllOf(rows.Where, appended.Where), appended.Reason ?? rows.Reason ?? "");
            }
        }

        // As measured: after a new row and after a change the row must be one that the contact can read.
        if (!caller.IsEnhanced || rows.IsNothing || privilege is not (Privilege.Create or Privilege.Write)) return rows;
        var readable = await PortalAsync(question, own, Privilege.Read, user, cancellationToken);
        return readable.IsNothing ? readable : Rows(RowPredicate.AllOf(rows.Where, readable.Where), $"No row that the contact can read has {privilege} on '{table}'.");
    }

    /// <summary>
    /// What a new row must be to have a lookup set, with enhanced authorization: as measured, Dataverse asks for both append privileges on the new row
    /// as well as on the row that it points to.
    /// </summary>
    public ValueTask<RuleAnswer> NewRowWithLookupAsync(Caller caller, TableInfo table, CancellationToken cancellationToken) =>
        FilteredAsync(caller, table, Privilege.Append, RowPredicate.Everything, $"No row that the contact can append has a lookup on '{table.Name}'.", null, cancellationToken);

    /// <summary>The rows of a table that the site's own security gives the contact for one privilege.</summary>
    private async ValueTask<RuleAnswer> PortalAsync(RuleQuestion question, TableInfo table, Privilege privilege, Guid? mappedUser, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        var (rows, fault) = await baseline.CompileAsync(caller.Model!, caller.ContactId!.Value, caller.Contact.ParentAccount, caller.Roles, table.Name, privilege, mappedUser, cancellationToken);
        if (fault is not null) return Refuse(fault);
        var none = $"No table permission of the contact gives {privilege} on '{table.Name}'.";
        // Dataverse applies the generated filters itself to the user of the contact.
        if (question.Baseline is BaselineAs.Permissions) return Rows(rows, none);
        return await FilteredAsync(caller, table, privilege, rows, none, question.Evaluations, cancellationToken);
    }

    /// <summary>
    /// For a query that the application sends on a site with enhanced authorization: the portal decides there by what it has generated from the
    /// permissions, which can lag behind them and lack some. So both the records and the stored filters must allow a row.
    /// </summary>
    private async ValueTask<RuleAnswer> FilteredAsync(
        Caller caller, TableInfo table, Privilege privilege, RowPredicate rows, string none, Evaluations? evaluations, CancellationToken cancellationToken)
    {
        if (!caller.IsEnhanced || rows is RowPredicate.NoRow) return Rows(rows, none);
        var parts = new List<RowPredicate>(3) { rows };
        foreach (var needed in FiltersFor(privilege))
        {
            var (filtered, why, unread) = await filters.ForAsync(caller, table, needed, EverythingCounts(caller, table.Name, needed), cancellationToken);
            if (why is null)
            {
                parts.Add(filtered);
                continue;
            }

            // A list of the other parts of the rule would be shorter than the portal's, and nobody could see that.
            if (unread && evaluations is not null) evaluations.Overflow = why;
            return Refuse(why);
        }

        return Rows(RowPredicate.AllOf(parts), none);
    }

    /// <summary>The filter of a Create privilege says nothing about the new row. Any other one without a condition needs a Global permission.</summary>
    internal static bool EverythingCounts(Caller caller, string table, Privilege filter) =>
        filter is Privilege.Create || BaselineCompiler.HasGlobal(caller.Model!, caller.Roles, table, filter);

    /// <summary>
    /// Which record filters of the portal a right needs. As measured, a link asks Dataverse for both directions. A row that is deleted or linked must be
    /// one that the user can read, as where the request is sent as that user. A new row does not exist yet, and a change is followed by a check of Read.
    /// </summary>
    internal static Privilege[] FiltersFor(Privilege privilege) => privilege switch
    {
        Privilege.Append or Privilege.AppendTo => [Privilege.Read, Privilege.Append, Privilege.AppendTo],
        Privilege.Delete => [Privilege.Read, Privilege.Delete],
        _ => [privilege],
    };

    private async ValueTask<RuleAnswer> PathAsync(PathRule rule, Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        if (caller.ContactId is not { } contactId || question.Table is not { } table) return Refuse("Only a signed-in contact has access paths.");
        var (path, problems) = await facts.PathAsync(caller.Environment, rule.Name, cancellationToken);
        if (path is null) return Refuse($"The access path '{rule.Name}' cannot be used: {string.Join(' ', problems)}");
        if (path.Target.Name != table) return Refuse($"The access path '{path.Name}' leads to '{path.Target.Name}' and not to '{table}'.");
        if (!path.Allows.HasFlag(privilege)) return NoRight($"The access path '{path.Name}' does not allow {privilege}.");

        var rows = RowPredicate.Equal(path.Levels[0].Link.Up.PrimaryKey, contactId);
        var first = path.LevelsReadFirst();
        PathGrants? grants = null;
        if (first > 0)
        {
            grants = (await facts.GrantsAsync(path, new ContactKey(caller.Site, contactId), caller.MaxAge, caller.Purpose, cancellationToken)).Value;
            if (grants.Refusal is { } refusal)
            {
                question.Evaluations.Overflow = refusal;
                return Refuse(refusal);
            }

            rows = grants.Scope;
        }

        var now = time.GetUtcNow();
        foreach (var level in path.Levels.Skip(first)) rows = level.After(rows, now);
        if (grants is not null)
        {
            var isLast = first == path.Levels.Count;
            // What was read stands for the conditions of the levels. A write to their own table can change it, and then nobody knows the rows after it.
            if (question is { Kind: not TargetKind.Create, Changes: { } set } && path.Levels.Take(isLast ? first - 1 : first).Any(level => LooksAt(level, table, set.Keys)))
                return Refuse($"The access path '{path.Name}' was read before this write, and the write changes what it was read from.");
            // The list of IDs says which rows are reached now. A new row, or new values of an old one, are judged by what the last level asks.
            if (isLast && (question.Kind is TargetKind.Create || (question.Changes is { } changes && LooksAt(path.Levels[^1], table, changes.Keys))))
            {
                if (await ByValuesAsync(path, grants, question, now, cancellationToken) is not { } byValues)
                    return Refuse($"The access path '{path.Name}' cannot follow more than {PathReader.MostIds} rows below this one.");
                rows = byValues;
            }
        }

        return Rows(rows, $"The access path '{path.Name}' leads the contact to no row.");
    }

    /// <summary>Whether the level reads one of these columns of the table.</summary>
    private static bool LooksAt(PathLevel level, string table, IEnumerable<string> columns) => columns.Any(column =>
        (!level.Link.IsManyToMany && level.Link.Source == (table, column))
        || (level.Link.Own.Name == table && (column == level.Hierarchy || level.Where.Any(condition => condition.Column == column))));

    /// <summary>
    /// The rows of a last level that includes the rows below, told by their columns: the row belongs to the level itself, or its parent is reached. For a
    /// row that exists, parents at or below it do not count: they are reached only through it, or through a cycle. Null when there are too many of those.
    /// </summary>
    private async ValueTask<RowPredicate?> ByValuesAsync(AccessPath path, PathGrants grants, RuleQuestion question, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var level = path.Levels[^1];
        var itself = grants.Before is { } before ? level.After(PathReader.In(level.Link.Up, before), now) : RowPredicate.Nothing;
        IEnumerable<Guid> parents = grants.Reached ?? [];
        if (question.Kind is not TargetKind.Create && question.RecordId is { } id)
        {
            var below = await facts.BelowAsync(question.Caller, level.Link.Own.Name, id, cancellationToken);
            if (below is null) return null;
            parents = parents.Except(below);
        }

        return RowPredicate.AnyOf(itself, RowPredicate.In(level.Hierarchy!, [.. parents.Select(parent => (object)parent)]));
    }

    private async ValueTask<RuleAnswer> MayCreateAsync(MayCreateRule rule, RuleQuestion question, CancellationToken cancellationToken)
    {
        if (question.Evaluations.TryGet(rule, out var known)) return known;
        IReadOnlyDictionary<string, object?> values = new Dictionary<string, object?>();
        if (rule.Lookup is { } lookup)
        {
            if (question is not { Table: { } table, RecordId: { } id, Kind: not TargetKind.Create }) return Refuse($"{rule} needs a record to create the row below.");
            values = new Dictionary<string, object?> { [lookup] = new RowReference(table, id) };
        }
        else if (rule.Values is { } read)
        {
            if (question.Input is not { } input || !rule.Input!.IsInstanceOfType(input)) return Refuse($"{rule} needs the input, and there is none here.");
            values = RowValues.From(read(input));
        }

        var refusal = await creates().RefusalAsync(question.Caller, rule.Table, values, cancellationToken);
        var answer = refusal is null ? Yes : NoRight($"The caller may not create this row in '{rule.Table}'. {refusal}");
        question.Evaluations.Add(rule, answer);
        return answer;
    }

    private async ValueTask<RuleAnswer> WhereAsync(WhereRule rule, RuleQuestion question, CancellationToken cancellationToken)
    {
        if (question.Table is not { } name || question.Kind is TargetKind.Create) return Refuse($"{rule} needs a row that exists.");
        var (where, problem) = await ConditionsAsync(rule, name, rule.Conditions, question.Caller, cancellationToken);
        if (problem is not null) return Refuse(problem);
        // After a write the columns can have other values, and closing an open order must be possible.
        return Rows(question.Changes is { } changes && rule.Conditions.Any(condition => changes.ContainsKey(condition.Column)) ? new RowPredicate.AsStored(where) : where, "");
    }

    private async ValueTask<RuleAnswer> WhereRowAsync(WhereRowRule rule, RuleQuestion question, CancellationToken cancellationToken)
    {
        if (question.Evaluations.TryGet(rule, out var known)) return known;
        if (question.Input is not { } input || !rule.Input!.IsInstanceOfType(input)) return Refuse($"{rule} needs the input, and there is none here.");
        if (rule.Id(input) is var id && id == Guid.Empty) return Refuse($"{rule}: the input names no row.");
        var caller = question.Caller;
        var (where, problem) = await ConditionsAsync(rule, rule.Table, rule.Conditions, caller, cancellationToken);
        if (problem is not null) return Refuse(problem);
        var key = (await catalog.FindAsync(caller.Environment, rule.Table, cancellationToken))!.PrimaryKey;
        (where, var refusal) = await planner.FitAsync(caller.Environment, rule.Table, RowPredicate.AllOf(RowPredicate.Equal(key, id), where), 0, 0, caller.Purpose, cancellationToken);
        var answer = refusal is not null ? Refuse(refusal)
            : where is not RowPredicate.NoRow && await application.FindIdsAsync(caller.Environment, rule.Table, where, 1, caller.Purpose, cancellationToken) is { Count: 1 } ? Yes
            : Refuse($"The row that the input names does not fit {rule}.");
        question.Evaluations.Add(rule, answer);
        return answer;
    }

    /// <summary>The conditions in the types of the columns. The start has checked them, but a column can be deleted at any time.</summary>
    private async ValueTask<(RowPredicate Where, string? Problem)> ConditionsAsync(
        Rule rule, string name, IReadOnlyList<Configuration.PathCondition> conditions, Caller caller, CancellationToken cancellationToken)
    {
        if (await catalog.FindAsync(caller.Environment, name, cancellationToken) is not { } table) return (RowPredicate.Nothing, $"The table '{name}' does not exist.");
        var problems = new List<string>();
        var now = time.GetUtcNow();
        var parts = conditions.Select(condition => AccessPathCompiler.Condition(table, condition, rule.ToString()!, problems)).ToList();
        return problems.Count > 0 ? (RowPredicate.Nothing, string.Join(' ', problems)) : (RowPredicate.AllOf(parts.Select(part => part!.At(now))), null);
    }

    private async ValueTask<RuleAnswer> CustomAsync(CustomRule rule, Privilege privilege, RuleQuestion question, CancellationToken cancellationToken)
    {
        if (!question.Evaluations.TryGet(rule, out var answer))
        {
            string? key = null;
            if (question.Table is { } table)
            {
                key = (await catalog.FindAsync(question.Caller.Environment, table, cancellationToken))?.PrimaryKey;
                if (key is null) return Refuse($"The table '{table}' does not exist.");
            }

            RuleAdvice? advice = null;
            if (rule.Advice is { } check)
            {
                (advice, var fault) = await AdviceAsync(check, question, key, cancellationToken);
                if (advice is null) return Refuse(fault!);
            }

            answer = await evaluators.AskAsync(rule, question, key, advice, cancellationToken);
        }

        // Advice used the stored filters. When the consumer follows it, reapply the original rule in this branch,
        // including the mapped user's permissions. The outcome alone would lose the row filter.
        return answer.FollowRule ? await AskAsync(rule.Advice!, privilege, question, cancellationToken) : answer;
    }
}

/// <summary>The ways of <see cref="RuleReader.WaysAsync"/>. Without any, <see cref="Refused"/> is why.</summary>
internal readonly record struct RuleWays(IReadOnlyList<RowWay> Ways, RuleAnswer Refused);
