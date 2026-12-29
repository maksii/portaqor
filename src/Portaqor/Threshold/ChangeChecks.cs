using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Checks a write to a row that exists: updating, deleting and linking it.</summary>
internal sealed class ChangeChecks(WriteRules write, RuleReader rules, RowAccessMaker accesses, QueryPlanner planner, IDataverseConnection dataverse, IApplicationConnection application, ITableCatalog catalog, TimeProvider time)
{
    /// <summary>A row that was read longer ago is read again.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);

    private const int MostRounds = 3;

    public async Task<CheckedUpdate> UpdateAsync(CallState call, DataRules data, CheckedRow row, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        WriteRules.Require(data, Privilege.Write);
        var check = await StartAsync(call, data, row, cancellationToken);
        var wanted = WriteRules.Declared(call, data, check.Table, values);
        await write.ThrowIfStampDecidesAsync(data, check.Table, check.Caller, cancellationToken);
        var lookups = wanted.Keys.Where(name => check.Table.Columns[name].Kind is ColumnKind.Lookup).ToList();
        // Without the stored value nobody knows which row was linked before.
        if (lookups.Any(name => !row.Values.Values.ContainsKey(name))) check = await ReadAsync(check, await AskAsync(Question(check, Privilege.Write), cancellationToken), cancellationToken);

        for (var round = 0; round < MostRounds; round++)
        {
            var stored = check.Row;
            var changed = wanted.Where(entry => !lookups.Contains(entry.Key) || !Equals(stored.Values.Values[entry.Key], entry.Value)).ToDictionary(StringComparer.Ordinal);
            await write.ThrowIfDecidesAsync(call, data, check.Table, changed.Keys, check.Caller, cancellationToken);
            var needed = await AfterAsync(check, changed, [.. lookups.Where(changed.ContainsKey)], cancellationToken);
            if (!IsFresh(check, needed)) check = await ReadAsync(check, needed, cancellationToken);
            // Somebody linked another row meanwhile, so the questions about the row before were the wrong ones.
            if (lookups.Any(name => !Equals(stored.Values.Values[name], check.Row.Values.Values[name]))) continue;
            foreach (var (name, value) in OriginatorStamp.For(write.Stamp(check.Table.Name), check.Table, call, creating: false)) changed[name] = value;
            return new CheckedUpdate(check.Row, changed);
        }

        throw new PortaqorException(ErrorCode.Conflict, $"{data.Label}: the row changed again and again while it was checked.");
    }

    public async Task<CheckedRow> DeleteAsync(CallState call, DataRules data, CheckedRow row, CancellationToken cancellationToken)
    {
        WriteRules.Require(data, Privilege.Delete);
        var check = await StartAsync(call, data, row, cancellationToken);
        await write.ThrowIfRemovesMoreAsync(data, check.Table, check.Caller, cancellationToken);
        return await CurrentAsync(check, Privilege.Delete, cancellationToken);
    }

    public async Task<CheckedLink> LinkAsync(CallState call, DataRules data, CheckedRow row, string relationship, Guid otherId, CancellationToken cancellationToken)
    {
        WriteRules.Require(data, Privilege.Write);
        if (data.Links.Where(link => link.Name == relationship).ToList() is not [var link]) throw new InvalidOperationException($"{data.Label}: the relationship '{relationship}' is not declared with Links.");
        if (otherId == Guid.Empty) throw new InvalidOperationException($"{data.Label}: an empty ID cannot be linked.");
        WriteRules.ThrowIfOtherId(call, data, link, otherId);
        var check = await StartAsync(call, data, row, cancellationToken);
        if (!check.Table.ManyToMany.TryGetValue(relationship, out var many) || !Connects(many, check.Table.Name, link.Table))
            throw new InvalidOperationException($"{data.Label}: '{relationship}' is no many-to-many relationship between '{check.Table.Name}' and '{link.Table}'.");
        await write.ThrowIfDecidesAsync(call, data, check.Table, [relationship], check.Caller, cancellationToken);

        // The ways in which the row may be changed, and of them those whose caller may also link the other row.
        var ways = new List<RowWay>(2);
        foreach (var way in await AskAsync(Question(check, Privilege.Write | Privilege.AppendTo), cancellationToken))
        {
            var other = await Linked(check, way).QuestionAsync(link, otherId, cancellationToken);
            var questions = Questions(check);
            if (await questions.HoldsAsync(() => questions.IsTrue(other), cancellationToken)) ways.Add(way);
        }

        if (ways.Count == 0) throw LinkedRows.Refused(link);
        var current = IsFresh(check, ways) ? check.Row : (await ReadAsync(check, ways, cancellationToken)).Row;
        return new CheckedLink(current, relationship, new RowReference(link.Table, otherId));
    }

    private async ValueTask<Check> StartAsync(CallState call, DataRules data, CheckedRow row, CancellationToken cancellationToken)
    {
        if (row.Table != data.Table) throw new InvalidOperationException($"{data.Label} is about '{data.Table}' and not about '{row.Table}'.");
        var table = await write.TableAsync(call, data.Table, cancellationToken);
        var caller = await write.CallerAsync(call, cancellationToken);
        var isFresh = ReferenceEquals(row, call.Decision?.Row) && time.GetElapsedTime(row.CheckedAt) <= FreshFor;
        return new Check(data, table, caller, row, isFresh);
    }

    /// <summary>What must hold for the stored row before the update, and what must hold for it so that the row after the update is allowed too.</summary>
    private async ValueTask<IReadOnlyList<RowWay>> AfterAsync(Check check, Dictionary<string, object?> changed, List<string> links, CancellationToken cancellationToken)
    {
        var data = check.Data;
        var privileges = links.Count > 0 ? Privilege.Write | Privilege.AppendTo : Privilege.Write;
        var before = Question(check, privileges);
        var waysBefore = await AskAsync(before, cancellationToken);
        var waysAfter = await AskAsync(before with { Changes = changed, Evaluations = before.Evaluations.Without(rule => rule is CustomRule custom && (custom.Advice is not null || custom.DecidesBy.Any(changed.ContainsKey))) }, cancellationToken);
        // The application may not write every column.
        var secured = WriteRules.SecuredForApplication(check.Caller, data, check.Table, changed.Keys);

        var image = new AfterImage(check.Table, Unset.Stored, changed);
        var questions = Questions(check);
        var needed = new List<RowWay>(2);
        PortaqorException? refusal = secured is null ? null : WriteRules.Denied(secured);
        foreach (var (rowsBefore, rowsAfter) in Pairs(waysBefore, waysAfter))
        {
            if (secured is not null && rowsBefore.As is null) continue;
            var others = await LookupQuestionsAsync(check, rowsBefore, changed, links, cancellationToken);
            var way = rowsBefore;
            LinkRule? refused = null;
            var holds = await questions.HoldsAsync(
                () =>
                {
                    refused = others.FirstOrDefault(other => !questions.IsTrue(other.Question)).Link;
                    way = refused is not null ? rowsBefore with { Where = RowPredicate.Nothing }
                        : new RowWay(rowsBefore.As, RowPredicate.AllOf(rowsBefore.Where, image.Reduce(rowsAfter.Where, questions.IsTrue)), RowPredicate.AllOf(rowsBefore.Beside, image.Reduce(rowsAfter.Beside, questions.IsTrue)));
                    return way.Where is not RowPredicate.NoRow && way.Beside is not RowPredicate.NoRow;
                },
                cancellationToken);
            if (holds) needed.Add(way);
            else if (refused is not null) refusal = LinkedRows.Refused(refused);
        }

        return needed.Count > 0 ? needed : throw (refusal ?? WriteRules.Denied($"{data.Label}: the row would not be allowed after the change."));

        // The same caller before and after.
        static IEnumerable<(RowWay Before, RowWay After)> Pairs(IReadOnlyList<RowWay> before, IReadOnlyList<RowWay> after) =>
            from one in before
            from other in after
            where one.As == other.As
            select (one, other);
    }

    // Check both the old and new targets of every changed lookup.
    private async ValueTask<List<(LinkRule Link, RowQuestion Question)>> LookupQuestionsAsync(
        Check check, RowWay rowsBefore, Dictionary<string, object?> changed, List<string> links, CancellationToken cancellationToken)
    {
        var data = check.Data;
        var linked = Linked(check, rowsBefore);
        var others = new List<(LinkRule Link, RowQuestion Question)>();
        foreach (var name in links)
        {
            foreach (var target in new[] { changed[name], check.Row.Values.Values[name] }.OfType<RowReference>())
            {
                var link = data.Lookups.FirstOrDefault(link => link.Name == name && link.Table == target.Table)
                    ?? throw WriteRules.Denied($"{data.Label}: '{name}' points to a row of '{target.Table}', which is not declared with Lookup.");
                others.Add((link, await linked.QuestionAsync(link, target.Id, cancellationToken)));
            }
        }

        return others;
    }

    private async Task<CheckedRow> CurrentAsync(Check check, Privilege privileges, CancellationToken cancellationToken)
    {
        var needed = await AskAsync(Question(check, privileges), cancellationToken);
        return IsFresh(check, needed) ? check.Row : (await ReadAsync(check, needed, cancellationToken)).Row;
    }

    /// <summary>The row was just read, and the filter of that query already said what is needed now.</summary>
    private static bool IsFresh(Check check, IReadOnlyList<RowWay> needed) => check.IsFresh && needed.Any(way => RowAccessMaker.Covers(check.Row.Access, way));

    private async Task<Check> ReadAsync(Check check, IReadOnlyList<RowWay> needed, CancellationToken cancellationToken)
    {
        string? reason = null;
        foreach (var way in needed)
        {
            var (access, refusal) = await accesses.MakeAsync(check.Caller, check.Table.Name, way, 0, 1, cancellationToken);
            if (access is null)
            {
                reason = refusal;
                continue;
            }

            var row = access is RowAccess.Refused ? null
                : await dataverse.FindAsync(check.Caller.Call, access, check.Table.Name, check.Row.Id, ColumnsOf(check.Data, check.Table), cancellationToken);
            if (row is not null) return check with { Row = row, IsFresh = true };
        }

        throw WriteRules.Denied($"{check.Data.Label}: {reason ?? "the row does not exist, or it is not allowed before or after the change."}");
    }

    /// <summary>Declared columns, and the lookups whose stored value a check needs.</summary>
    public static IReadOnlyCollection<string> ColumnsOf(DataRules data, TableInfo table) => [.. data.Reads.Concat(data.Lookups.Select(link => link.Name)).Append(table.PrimaryKey).Distinct()];

    private static RuleQuestion Question(Check check, Privilege privileges) => new()
    {
        Caller = check.Caller,
        Rule = check.Data.Rule,
        Kind = TargetKind.Record,
        Table = check.Table.Name,
        Privileges = privileges,
        ForPath = check.Data.ForPath,
        RecordId = check.Row.Id,
        Input = WriteRules.InputOf(check.Caller.Call),
    };

    private async ValueTask<IReadOnlyList<RowWay>> AskAsync(RuleQuestion question, CancellationToken cancellationToken)
    {
        var (ways, refused) = await rules.WaysAsync(question, cancellationToken);
        if (ways.Count > 0) return ways;
        question.Evaluations.ThrowIfOutage();
        throw WriteRules.Denied(refused.Reason!);
    }

    private LinkedRows Linked(Check check, RowWay way) => new(rules, catalog, check.Caller, check.Data, way.As is not null);

    private RowQuestions Questions(Check check) => new(dataverse, application, catalog, planner, check.Caller);

    private static bool Connects(ManyToManyRelationship many, string one, string other) =>
        (many.FirstTable == one && many.SecondTable == other) || (many.FirstTable == other && many.SecondTable == one);

    private sealed record Check(DataRules Data, TableInfo Table, Caller Caller, CheckedRow Row, bool IsFresh);
}
