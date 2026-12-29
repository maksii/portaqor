using Portaqor.Definitions;
using Portaqor.Tether;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>Decides about rows that exist: one that the caller names, one that a rule finds, and lists.</summary>
internal sealed class RowDecisions(RuleReader rules, RowAccessMaker accesses, QueryPlanner planner, IDataverseConnection dataverse, IApplicationConnection application, ITableCatalog catalog, AccessFacts facts)
{
    /// <summary>Conditions that stay free for the filter of a handler.</summary>
    private const int ConditionsOfHandler = 100;

    public async Task<Decision> RecordAsync(Caller caller, AccessRequest request, AuthorizationInfo authorization, CancellationToken cancellationToken)
    {
        var data = request.Rules;
        if (await catalog.FindAsync(caller.Environment, data.Table!, cancellationToken) is not { } table) return Decision.Denied(authorization, $"The table '{data.Table}' does not exist.");
        if (data.Target is TargetKind.Record && (request.RecordId is not { } named || named == Guid.Empty)) return Decision.Denied(authorization, "No row is named.");

        var question = Question(caller, request);
        var (ways, refused) = await rules.WaysAsync(question, cancellationToken);
        if (ways.Count == 0)
        {
            question.Evaluations.ThrowIfOutage();
            return Decision.Denied(authorization, refused.Reason!);
        }

        if (await SecuredAsync(caller, data, cancellationToken) is { } secured)
        {
            ways = [.. ways.Where(way => way.As is not null)];
            if (ways.Count == 0) return Decision.Denied(authorization, secured);
        }

        return await ReadRecordAsync(question, request, table, ways, authorization, cancellationToken);
    }

    private async ValueTask<Decision> ReadRecordAsync(
        RuleQuestion question, AccessRequest request, TableInfo table, IReadOnlyList<RowWay> ways, AuthorizationInfo authorization, CancellationToken cancellationToken)
    {
        var caller = question.Caller;
        var data = request.Rules;
        string? reason = null;
        string? missing = null;
        var isNamed = data.Target is TargetKind.Record;
        foreach (var way in ways)
        {
            var candidate = isNamed ? request.RecordId : OnlyId(way.All, table.PrimaryKey);
            if (candidate is not { } id)
            {
                reason ??= "The rules do not find exactly one row.";
                continue;
            }

            isNamed = true;
            var (access, refusal) = await accesses.MakeAsync(caller, table.Name, way, 0, 1, cancellationToken);
            if (access is null)
            {
                reason = refusal;
                continue;
            }

            var (row, rights) = await FindAsync(caller, request, table, access, id, cancellationToken);
            if (row is null) continue;
            if (access is RowAccess.Mapped mapped && !await MayChangeAsync(question, mapped, rights, table, id, cancellationToken))
            {
                missing = "The row is there, but the contact does not have every right on it that this needs.";
                continue;
            }

            return await RefusedLinkAsync(caller, request, row, cancellationToken) is { } link
                ? Decision.Denied(authorization, LinkedRows.Refused(link).Message)
                : Decision.Allowed(authorization, access, row);
        }

        return await DenyRecordAsync(question, table, authorization, reason, missing, cancellationToken);
    }

    private async ValueTask<Decision> DenyRecordAsync(
        RuleQuestion question, TableInfo table, AuthorizationInfo authorization, string? reason, string? missing, CancellationToken cancellationToken)
    {
        question.Evaluations.ThrowIfOutage();
        if (reason is not null) return Decision.Denied(authorization, reason);
        if (missing is null && question.RecordId is { } id) missing = await RefusingPartAsync(question, table, id, cancellationToken);
        return Decision.Denied(authorization, missing ?? NoRowFits, true);
    }

    private ValueTask<RecordFacts.RecordRead> FindAsync(Caller caller, AccessRequest request, TableInfo table, RowAccess access, Guid id, CancellationToken cancellationToken)
    {
        if (access is RowAccess.Refused) return default;
        var data = request.Rules;
        // A handler can ask about another registration, for example when starting a job.
        // Its opt-in covers only its own record, never the nested call's check.
        var shared = request.Call.Definition is OperationDefinition { SharesRecordCheck: true } operation && ReferenceEquals(data, operation.Data);
        if (access is RowAccess.Filtered filter and not RowAccess.Mapped { Beside: not EveryRow }
            && caller.ContactId.HasValue && caller.RecordAge(data) > TimeSpan.Zero
            && data is { Target: TargetKind.Record, Reads.Count: 0, Lookups.Count: 0, Links.Count: 0 }
            && (shared || SharesRead(request)))
            return facts.Records.FindAsync(caller, data, table, filter, id, shared, cancellationToken);

        return ReadFreshAsync(caller, data, table, access, id, cancellationToken);
    }

    private static bool SharesRead(AccessRequest request) =>
        request.Rules.Named is Privilege.Read && request.Call.Definition is OperationDefinition { ReadOnly: true, IsFileAction: false, ExpectsVersion: null } or JobDefinition;

    private async ValueTask<RecordFacts.RecordRead> ReadFreshAsync(Caller caller, DataRules data, TableInfo table, RowAccess access, Guid id, CancellationToken cancellationToken) =>
        new(await dataverse.FindAsync(caller.Call, access, table.Name, id, ChangeChecks.ColumnsOf(data, table), cancellationToken));

    private const string NoRowFits = "No row with this ID fits the rules.";

    /// <summary>
    /// For staff: which part of a rule with <c>All</c> does not let this row through. Null when that cannot be said. All parts are asked, so the time of
    /// the answer does not tell the page which one it was.
    /// </summary>
    private async Task<string?> RefusingPartAsync(RuleQuestion question, TableInfo table, Guid id, CancellationToken cancellationToken)
    {
        if (question.Rule is not AllRule rule) return null;
        var caller = question.Caller;
        string? refusing = null;
        try
        {
            foreach (var part in rule.Parts)
            {
                // The evaluators have answered already, and their answers are kept with the question.
                var answer = await rules.AskAsync(question with { Rule = part }, cancellationToken);
                var reason = answer.Reason;
                if (!answer.IsNothing)
                {
                    if (answer.Where is EveryRow) continue;
                    var (where, refusal) = await planner.FitAsync(caller.Environment, table.Name, AllOf(Equal(table.PrimaryKey, id), answer.Where), 0, 0, caller.Purpose, cancellationToken);
                    if (refusal is null && where is not NoRow && await application.FindIdsAsync(caller.Environment, table.Name, where, 1, caller.Purpose, cancellationToken) is { Count: 1 }) continue;
                    reason = refusal ?? $"No row with this ID fits the part '{part}' of the rule.";
                }

                refusing ??= reason;
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The refusal stands. Only its reason stays general.
        }

        return refusing;
    }

    /// <summary>
    /// A decision that asks for more than Read is good only when Dataverse would let the user of the contact do it: an operation can do something
    /// else before it writes, or instead. The table permissions have been asked already.
    /// </summary>
    private async ValueTask<bool> MayChangeAsync(RuleQuestion question, RowAccess.Mapped access, RecordFacts.MappedCheck check, TableInfo table, Guid id, CancellationToken cancellationToken)
    {
        if (check is RecordFacts.MappedCheck.Allowed) return true;
        if (check is RecordFacts.MappedCheck.Denied) return false;
        var caller = question.Caller;
        var needed = question.Privileges & (Privilege.Create | Privilege.Write | Privilege.Delete | Privilege.Append | Privilege.AppendTo);
        if (needed is Privilege.None) return true;
        if (check is RecordFacts.MappedCheck.Unchecked && await dataverse.RightsAsync(caller.Call, access, table.Name, id, cancellationToken) is { } rights)
            return (rights & needed) == needed;

        // Rows without an owner: the stored filters say it.
        var stored = await rules.AskAsync(question with { Evaluations = new Evaluations() }, cancellationToken);
        if (stored.IsNothing) return false;
        var (where, refusal) = await planner.FitAsync(caller.Environment, table.Name, AllOf(Equal(table.PrimaryKey, id), stored.Where), 0, 0, caller.Purpose, cancellationToken);
        return refusal is null && where is not NoRow && await application.FindIdsAsync(caller.Environment, table.Name, where, 1, caller.Purpose, cancellationToken) is { Count: 1 };
    }

    public async Task<Decision> ListAsync(Caller caller, AccessRequest request, AuthorizationInfo authorization, CancellationToken cancellationToken)
    {
        var data = request.Rules;
        var question = Question(caller, request);
        var (ways, refused) = await rules.WaysAsync(question, cancellationToken);
        // One query cannot be sent as two callers, and as the user of the contact it cannot join what that user may not read. Dataverse also applies only
        // the right to read to a list, so it would not say which rows the user may change. Then the application asks with the records and the stored filters.
        var isMoreThanRead = (question.Privileges & ~Privilege.Read) is not Privilege.None;
        if (RuleReader.ActsForContact(question) && (ways.Count > 1 || (ways is [{ As: not null } only] && (isMoreThanRead || only.Beside.CountLinks() > 0))))
        {
            var mixed = await rules.AskAsync(question, cancellationToken);
            (ways, refused) = (mixed.IsNothing ? [] : [RowWay.Application(mixed.Where)], mixed);
        }

        if (ways.Count == 0)
        {
            question.Evaluations.ThrowIfOutage();
            return refused.IsRefusal ? Decision.Denied(authorization, refused.Reason!) : Decision.Allowed(authorization, new RowAccess.Refused(refused.Reason!));
        }

        var way = ways[0];
        if (way.As is null && await SecuredAsync(caller, data, cancellationToken) is { } secured) return Decision.Denied(authorization, secured);
        var (access, refusal) = await accesses.MakeAsync(caller, data.Table!, way, data.ReadsFrom.Count, ConditionsOfHandler, cancellationToken);
        return access is null ? Decision.Denied(authorization, refusal!) : Decision.Allowed(authorization, access);
    }

    /// <summary>
    /// The portal leaves out the columns that column security protects, as the user of the contact may not read them. The application user may, so a
    /// registration with such a column is refused where the application reads for a rule with the baseline on a site with enhanced authorization. Read
    /// as the user of the contact the column comes back empty.
    /// </summary>
    private async ValueTask<string?> SecuredAsync(Caller caller, DataRules data, CancellationToken cancellationToken)
    {
        if (!caller.IsEnhanced || !data.Rule.Contains<BaselineRule>()) return null;
        var read = data.ReadsFrom.SelectMany(from => from.Value.Select(column => (Table: from.Key, Column: column)))
            .Concat(data.Reads.Concat(data.Lookups.Select(link => link.Name)).Select(column => (Table: data.Table!, Column: column)));
        foreach (var (name, column) in read)
        {
            if (await catalog.FindAsync(caller.Environment, name, cancellationToken) is { } table && table.TryGetColumn(column, out var info) && info.IsSecured)
                return $"The column '{column}' of '{name}' is protected by column security, so it is not read on a site with enhanced authorization.";
        }

        return null;
    }

    /// <summary>The rows among <paramref name="ids"/> that a scope allows. Asked together for all of them.</summary>
    /// <param name="caller">Who asks.</param>
    /// <param name="data">The rules of the scope.</param>
    /// <param name="ids">Without repetitions.</param>
    /// <param name="reasons">Null, or gets why each other row is refused. That costs a question for each of them.</param>
    /// <param name="cancellationToken">The caller does not wait any more.</param>
    public async Task<HashSet<Guid>> VisibleAsync(Caller caller, DataRules data, IReadOnlyCollection<Guid> ids, Dictionary<Guid, string>? reasons, CancellationToken cancellationToken)
    {
        var visible = new HashSet<Guid>();
        if (caller.Refusal is not null || await catalog.FindAsync(caller.Environment, data.Table!, cancellationToken) is not { } table)
        {
            foreach (var id in ids) reasons?.TryAdd(id, caller.Refusal ?? $"The table '{data.Table}' does not exist.");
            return visible;
        }

        var questions = reasons is null ? null : new Dictionary<Guid, RuleQuestion>(ids.Count);
        var (asked, outage) = await FiltersAsync(caller, data, table, ids, reasons, questions, cancellationToken);
        await FindVisibleAsync(caller, data, table, asked, visible, cancellationToken);

        // The rows that are missing now may be missing only because an evaluator could not ask.
        if (outage is not null && visible.Count < ids.Count) throw new PortaqorException(ErrorCode.Unavailable, outage.Message, outage);
        if (reasons is null) return visible;
        foreach (var id in ids.Where(id => !visible.Contains(id) && !reasons.ContainsKey(id))) reasons[id] = await RefusingPartAsync(questions![id], table, id, cancellationToken) ?? NoRowFits;
        return visible;
    }

    private async ValueTask<(List<(Guid Id, RowPredicate Where)> Asked, PortaqorException? Outage)> FiltersAsync(
        Caller caller, DataRules data, TableInfo table, IReadOnlyCollection<Guid> ids, Dictionary<Guid, string>? reasons, Dictionary<Guid, RuleQuestion>? questions, CancellationToken cancellationToken)
    {
        PortaqorException? outage = null;
        var asksEach = data.Rule.AsksEachRow;
        RuleAnswer? shared = null;
        var asked = new List<(Guid Id, RowPredicate Where)>(ids.Count);
        foreach (var id in ids)
        {
            RuleAnswer answer;
            if (shared is { } known && questions is null) answer = known;
            else
            {
                var question = new RuleQuestion { Caller = caller, Rule = data.Rule, Kind = TargetKind.Record, Table = table.Name, Privileges = data.Required, RecordId = id };
                answer = shared ?? await rules.AskAsync(question, cancellationToken);
                if (!asksEach) shared = answer;
                outage ??= question.Evaluations.Outage;
                questions?.Add(id, question);
            }

            if (answer.IsNothing) reasons?.TryAdd(id, answer.Reason!);
            if (answer.Where.Given(table.PrimaryKey, id) is var where and not NoRow) asked.Add((id, where));
        }

        return (asked, outage);
    }

    private async ValueTask FindVisibleAsync(Caller caller, DataRules data, TableInfo table, List<(Guid Id, RowPredicate Where)> asked, HashSet<Guid> visible, CancellationToken cancellationToken)
    {
        foreach (var group in asked.GroupBy(entry => entry.Where.Key))
        {
            var source = group.First().Where;
            facts.Changes?.Observe(caller.Environment, source);
            var (access, _) = await accesses.MakeAsync(caller, table.Name, RowWay.Application(source), 0, 1, cancellationToken);
            if (access is not RowAccess.Application asked_) continue;
            // Keep the full generated filter of the scope. For a simple read that requires the baseline,
            // Dataverse can enforce the mapped user's rights as well. A mixed rule or a join may need
            // application access. It never shares a grant with a query made as a different user.
            var user = caller.ActsAsUser && caller.ContactId is { } contact && data.Required is Privilege.Read
                && RequiresBaseline(data.Rule) && asked_.Where.CountLinks() == 0
                ? MappedUserDirectory.Find(caller.Model!, contact, caller.Contact).User : null;
            foreach (var part in group.Select(entry => entry.Id).Chunk(500))
                visible.UnionWith(caller.ContactId.HasValue
                    ? await facts.Records.VisibleAsync(caller, data, table, asked_.Where, user, part, cancellationToken)
                    : await application.FindIdsAsync(caller.Environment, table.Name, AllOf(PathReader.In(table, part), asked_.Where), part.Length, caller.Purpose, cancellationToken) ?? []);
        }
    }

    // An advisory baseline or one branch of Any does not require the contact to pass the baseline.
    private static bool RequiresBaseline(Rule rule) => rule is BaselineRule || rule is AllRule all && all.Parts.Any(RequiresBaseline);

    private static RuleQuestion Question(Caller caller, AccessRequest request) => new()
    {
        Caller = caller,
        Rule = request.Rules.Rule,
        Kind = request.Rules.Target,
        Table = request.Rules.Table,
        Privileges = request.Rules.Required,
        ForPath = request.Rules.ForPath,
        RecordId = request.Rules.Target is TargetKind.Record ? request.RecordId : null,
        Input = request.Input,
        IsOwner = request.IsOwner,
    };

    /// <summary>
    /// A link to a row that the input names is checked before the handler runs, so nothing happens for a foreign ID. One that the row has already is no
    /// change.
    /// </summary>
    private async Task<LinkRule?> RefusedLinkAsync(Caller caller, AccessRequest request, CheckedRow row, CancellationToken cancellationToken)
    {
        if (request.Input is not { } input) return null;
        var linked = new LinkedRows(rules, catalog, caller, request.Rules, row.Access is RowAccess.Mapped);
        var questions = new RowQuestions(dataverse, application, catalog, planner, caller);
        var asked = new List<(LinkRule Link, RowQuestion Question)>();
        foreach (var link in request.Rules.Lookups.Concat(request.Rules.Links))
        {
            if (link.Id?.Invoke(input) is not { } id) continue;
            if (row.Values.Values.GetValueOrDefault(link.Name) is RowReference stored && stored == new RowReference(link.Table, id)) continue;
            asked.Add((link, await linked.QuestionAsync(link, id, cancellationToken)));
        }

        LinkRule? refused = null;
        await questions.HoldsAsync(() => (refused = asked.FirstOrDefault(entry => !questions.IsTrue(entry.Question)).Link) is null, cancellationToken);
        return refused;
    }

    /// <summary>The ID of the one row that a predicate can allow. Null when it names none or could allow several.</summary>
    private static Guid? OnlyId(RowPredicate where, string key)
    {
        switch (where)
        {
            case Compare { Operator: CompareOperator.Equal } compare when compare.Column == key:
                return compare.Values[0] as Guid?;
            case And and:
                return Single(and.Items.Select(item => OnlyId(item, key)).Where(id => id is not null));
            case Or or:
                return Single(or.Items.Select(item => OnlyId(item, key)));
            default:
                return null;
        }

        static Guid? Single(IEnumerable<Guid?> ids) => ids.Distinct().ToList() is [var only] ? only : null;
    }
}
