using System.Collections.Frozen;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Checks new rows.</summary>
internal sealed class CreateChecks(
    WriteRules write, RuleReader rules, BaselineCompiler baseline, QueryPlanner planner, IDataverseConnection dataverse, IApplicationConnection application, ITableCatalog catalog)
{
    public async Task<IReadOnlyList<CreateAnswer>> CheckAsync(CallState call, DataRules data, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        WriteRules.Require(data, Privilege.Create);
        var table = await write.TableAsync(call, data.Table, cancellationToken);
        // Mistakes of the handler first: they concern the whole call.
        var declared = rows.Select(row => WriteRules.Declared(call, data, table, row)).ToList();
        return await CheckAsync(await write.CallerAsync(call, cancellationToken), data, table, declared, cancellationToken);
    }

    /// <summary>
    /// Why the caller may not create this row by the table permissions, or null. The question of <c>Rule.MayCreate</c>: the same checks as for a
    /// create, which nothing follows.
    /// </summary>
    public async Task<string?> RefusalAsync(Caller caller, string name, IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        if (caller.Refusal is { } refusal) return refusal;
        if (caller.ContactId is null) return "Only a signed-in contact has table permissions.";
        var table = await write.TableAsync(caller.Call, name, cancellationToken);
        var lookups = new List<LinkRule>();
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (CollectLookups(table, name, values, row, lookups) is { } problem) return problem;

        var data = new DataRules
        {
            Label = $"MayCreate({name})",
            Rule = Rule.Baseline(),
            Target = TargetKind.Create,
            Table = name,
            Named = Privilege.Create,
            Writes = row.Keys.Where(column => lookups.All(link => link.Name != column)).ToFrozenSet(StringComparer.Ordinal),
            Lookups = lookups,
            // Whether a write may change access is a question to the handler that writes. Nothing is written here.
            ChangesAccess = row.Keys.ToFrozenSet(StringComparer.Ordinal),
        };
        var answers = await CheckAsync(caller with { AsApplication = true }, data, table, [WriteRules.Declared(caller.Call, data, table, row)], cancellationToken);
        return answers[0].Refusal switch
        {
            null => null,
            { Code: ErrorCode.Denied } denied => denied.Message,
            var other => throw other,
        };
    }

    private static string? CollectLookups(TableInfo table, string name, IReadOnlyDictionary<string, object?> values, Dictionary<string, object?> row, List<LinkRule> lookups)
    {
        foreach (var (column, value) in values)
        {
            if (!table.TryGetColumn(column, out var info) || info.Kind is not ColumnKind.Lookup)
            {
                row.Add(column, value);
                continue;
            }

            // An empty lookup is one that the new row does not have.
            if (value is null) continue;
            var target = value is Guid id ? LookupTarget(name, column, info, id) : value;
            if (target is RowReference parent)
            {
                if (parent.Id == Guid.Empty) return $"'{column}' names no row.";
                lookups.Add(new LinkRule(column, parent.Table, null, Rule.Baseline()));
            }

            row.Add(column, target);
        }

        return null;
    }

    private static RowReference LookupTarget(string name, string column, ColumnInfo info, Guid id) =>
        info.Targets is [var only] ? new RowReference(only, id) : throw new InvalidOperationException($"MayCreate: '{column}' of '{name}' leads to several tables. Use a RowReference.");

    private async Task<IReadOnlyList<CreateAnswer>> CheckAsync(
        Caller caller, DataRules data, TableInfo table, List<Dictionary<string, object?>> declared, CancellationToken cancellationToken)
    {
        var call = caller.Call;
        await write.ThrowIfDecidesAsync(call, data, table, declared.SelectMany(row => row.Keys).Distinct(), caller, cancellationToken);

        var asker = await AskerAsync(caller, data, table, call.Input, WriteRules.InputOf(call), cancellationToken);
        var stamps = OriginatorStamp.For(write.Stamp(table.Name), table, call, creating: true).ToList();
        var news = new List<NewRow>(declared.Count);
        foreach (var values in declared)
        {
            var links = values.Where(entry => entry.Value is RowReference).Select(entry => ((string Name, RowReference Row))(entry.Key, (RowReference)entry.Value!)).ToList();
            if (asker.Parent is { } parent) values[data.Under!.Column] = parent;
            foreach (var (name, value) in stamps) values[name] = value;
            news.Add(await asker.RowAsync(values, links, Unset.Unknown, cancellationToken));
        }

        do
        {
            foreach (var row in news) row.Judge(asker.Questions.IsTrue);
        }
        while (await asker.Questions.AskAsync(cancellationToken));

        return [.. news.Select(row => Answer(row, table))];
    }

    /// <summary>
    /// Before the handler runs only the parent and the links that the input names are known. Every other value may still come, so this refuses only
    /// what no value can repair.
    /// </summary>
    public async Task<(RowAccess? Access, string? Refusal)> DecideAsync(Caller caller, AccessRequest request, CancellationToken cancellationToken)
    {
        var data = request.Rules;
        var table = await write.TableAsync(caller.Call, data.Table, cancellationToken);
        var asker = await AskerAsync(caller, data, table, request.Input ?? request.Call.Input, request.Input, cancellationToken);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (asker.Parent is { } parent) values.Add(data.Under!.Column, parent);
        var links = data.Lookups.Where(link => link.Id is not null).Select(link => (link.Name, Id: request.Input is { } input ? link.Id!(input) : null, link.Table))
            .Where(link => link.Id is not null).Select(link => (link.Name, new RowReference(link.Table, link.Id!.Value))).ToList();
        var row = await asker.RowAsync(values, links, Unset.Open, cancellationToken);
        await asker.Questions.HoldsAsync(() => row.Judge(asker.Questions.IsTrue), cancellationToken);
        row.ThrowIfOutage();
        return (row.Access, row.Refusal);
    }

    private static CreateAnswer Answer(NewRow row, TableInfo table)
    {
        try
        {
            row.ThrowIfOutage();
        }
        catch (PortaqorException outage)
        {
            return new CreateAnswer(null, outage);
        }

        return row.Access is { } access ? new CreateAnswer(new CheckedCreate(table.Name, Guid.CreateVersion7(), row.Values, access), null) : new CreateAnswer(null, WriteRules.Denied(row.Refusal!));
    }

    /// <remarks>
    /// <c>named</c>: The input that names the parent.<br/>
    /// <c>input</c>: What evaluators may see of it.
    /// </remarks>
    private async ValueTask<Asker> AskerAsync(Caller caller, DataRules data, TableInfo table, object? named, object? input, CancellationToken cancellationToken)
    {
        RowReference? parent = null;
        if (data.Under is { } under)
        {
            var id = under.Id(named ?? throw new InvalidOperationException($"{data.Label} has no input."));
            parent = new RowReference(under.Table, id);
        }

        var candidates = caller.ContactId is not null && data.Rule.Contains<BaselineRule>() ? await CandidatesAsync(caller, table, cancellationToken) : [];
        return new Asker(rules, catalog, caller, data, table, parent, input, candidates, new RowQuestions(dataverse, application, catalog, planner, caller));
    }

    /// <summary>
    /// The lookups that the contact's own permissions for new rows need: to the contact, or to his account. Portaqor fills them, so that no page has
    /// to be believed.
    /// </summary>
    private async ValueTask<IReadOnlyList<Candidate>> CandidatesAsync(Caller caller, TableInfo table, CancellationToken cancellationToken)
    {
        var found = new List<Candidate>();
        foreach (var permission in caller.Model is { Refusal: null } site ? site.On(table.Name) : [])
        {
            if (!permission.Privileges.HasFlag(Privilege.Create) || BaselineCompiler.Chain(caller.Model!, permission, caller.Roles, explain: false).Chain is null) continue;
            RowReference? owner = permission.Scope switch
            {
                PermissionScope.Contact => new RowReference("contact", caller.ContactId!.Value),
                PermissionScope.Account when caller.Contact.ParentAccount is { } account => new RowReference("account", account),
                _ => null,
            };
            if (owner is { } row && await catalog.FindAsync(caller.Environment, row.Table, cancellationToken) is { } up
                && baseline.Link(caller.Environment, table, up, permission.Relationship)?.Lookup is { } column) found.Add(new Candidate(column, row, permission.Name));
        }

        return found;
    }

    /// <summary>A lookup that a permission wants to be filled.</summary>
    private sealed record Candidate(string Column, RowReference Row, string Permission);

    /// <summary>How the row can be created: what the rules demand, and what must hold for the linked rows.</summary>
    private sealed record Way(
        RowAccess Access, RowPredicate Where, IReadOnlyList<(LinkRule Link, RowQuestion Question)> Links, IReadOnlyList<(Candidate Filled, RowQuestion Question)> Owned,
        RuleAnswer? WithLookup, RuleAnswer? Fills);

    /// <summary>Everything that is the same for all rows of one call.</summary>
    private sealed class Asker(RuleReader rules, ITableCatalog catalog, Caller caller, DataRules data, TableInfo table, RowReference? parent, object? input, IReadOnlyList<Candidate> candidates, RowQuestions questions)
    {
        // By whether the row is created as the user of the contact.
        private readonly LinkedRows _linked = new(rules, catalog, caller, data, false);
        private readonly LinkedRows _linkedAsUser = new(rules, catalog, caller, data, true);
        private readonly bool _asksEachRow = data.Rule.Contains<CustomRule>();
        private (RuleWays Said, List<(RowWay Way, RowAccess Access)> Allowed)? _known;

        public RowReference? Parent { get; } = parent;

        public RowQuestions Questions { get; } = questions;

        public async ValueTask<NewRow> RowAsync(Dictionary<string, object?> values, IReadOnlyList<(string Name, RowReference Row)> links, Unset unset, CancellationToken cancellationToken)
        {
            var evaluations = new Evaluations();
            if (_known is null || _asksEachRow)
            {
                var said = await rules.WaysAsync(Question(values, unset, evaluations), cancellationToken);
                _known = (said, [.. said.Ways.Select(way => (way, Access(way, _known?.Allowed)))]);
            }

            var (answer, allowed) = _known.Value;
            // The application may not write every column.
            var secured = WriteRules.SecuredForApplication(caller, data, table, values.Keys);
            var ways = new List<Way>(allowed.Count);
            foreach (var (way, access) in allowed.Where(entry => secured is null || entry.Way.As is not null))
            {
                var linked = way.As is null ? _linked : _linkedAsUser;
                var others = new List<(LinkRule, RowQuestion)>(links.Count);
                foreach (var (name, row) in links)
                {
                    var link = data.Lookups.First(link => link.Name == name && link.Table == row.Table);
                    others.Add((link, await linked.QuestionAsync(link, row.Id, cancellationToken)));
                }

                // A lookup that Portaqor may fill is set as well.
                var owned = new List<(Candidate, RowQuestion)>();
                if (linked.NeedsPortal)
                    foreach (var candidate in candidates.Where(candidate => !values.ContainsKey(candidate.Column)))
                        owned.Add((candidate, await linked.PortalAsync(candidate.Column, candidate.Row, cancellationToken)));

                // As the user of the contact Dataverse asks itself whether the new row may have lookups. The answer then only chooses the values.
                var lookups = linked.NeedsPortal ? await rules.NewRowWithLookupAsync(caller, table, cancellationToken) : (RuleAnswer?)null;
                ways.Add(new Way(access, way.All, others, owned, way.As is null ? lookups : null, way.As is null ? null : lookups));
            }

            // The table permissions and access paths have looked at the parent. A rule about the caller alone has not.
            var exists = Parent is { } above && (_asksEachRow || (!data.Rule.Contains<BaselineRule>() && !data.Rule.Contains<PathRule>()))
                && await catalog.FindAsync(caller.Environment, above.Table, cancellationToken) is { } up ? new RowQuestion(up.Name, up.PrimaryKey, above.Id, RowPredicate.Everything) : null;
            var refusal = ways.Count > 0 ? null : allowed.Count > 0 ? secured : answer.Refused.Reason;
            return new NewRow(table, values, unset, ways, exists, candidates, refusal, evaluations);
        }

        private RuleQuestion Question(IReadOnlyDictionary<string, object?> values, Unset unset, Evaluations evaluations) => new()
        {
            Caller = caller,
            Rule = data.Rule,
            Kind = TargetKind.Create,
            Table = table.Name,
            Privileges = data.Required & ~Privilege.Read,
            ForPath = data.ForPath,
            Under = data.Under,
            Parent = Parent,
            Input = input,
            Changes = unset is Unset.Open ? null : values,
            Evaluations = evaluations,
        };

        // One object for all rows with the same access, because rows of one access can share a request. The filter of a new row is never sent.
        private static RowAccess Access(RowWay way, List<(RowWay Way, RowAccess Access)>? known) =>
            known?.FirstOrDefault(entry => entry.Way.As == way.As).Access
            ?? (way.As is { } user ? new RowAccess.Mapped(user, way.All, RowPredicate.Everything) : new RowAccess.Application(way.All));
    }

    /// <summary>A row that is about to be created, and what is known about it so far.</summary>
    private sealed class NewRow(
        TableInfo table, IReadOnlyDictionary<string, object?> values, Unset unset, IReadOnlyList<Way> ways, RowQuestion? parent, IReadOnlyList<Candidate> candidates, string? refusal, Evaluations evaluations)
    {
        /// <summary>With the lookup that Portaqor filled.</summary>
        public IReadOnlyDictionary<string, object?> Values { get; private set; } = new Dictionary<string, object?>();

        /// <summary>Null when the row is refused.</summary>
        public RowAccess? Access { get; private set; }

        public string? Refusal { get; private set; }

        public bool Judge(Func<RowQuestion, bool> isTrue)
        {
            (Access, Refusal, Values) = (null, null, values);
            if (parent is not null && !isTrue(parent))
            {
                Refusal = $"The parent in '{parent.Table}' does not exist.";
                return false;
            }

            var reasons = new List<string>();
            if (refusal is not null) reasons.Add(refusal);
            // The first way that allows it: as the application what the rest of the rule gives, then as the user of the contact.
            foreach (var way in ways)
            {
                if (way.Links.FirstOrDefault(link => !isTrue(link.Question)).Link is { } refused) reasons.Add(LinkedRows.Refused(refused).Message);
                else if (Allows(way.Where, values))
                {
                    if (Appends(way, values, reasons)) return Take(way.Access, Filled(way) ?? values);
                }
                else if (unset is Unset.Unknown && Owned(way, reasons) is { } owned && Appends(way, owned, reasons)) return Take(way.Access, owned);
            }

            Refusal = reasons.Count > 0 ? string.Join(' ', reasons.Distinct()) : "The rules do not allow a row with these values.";
            return false;

            bool Allows(RowPredicate where, IReadOnlyDictionary<string, object?> image) => new AfterImage(table, unset, image).Reduce(where, isTrue) is RowPredicate.EveryRow;

            bool Appends(Way way, IReadOnlyDictionary<string, object?> image, List<string> reasons)
            {
                if (way.WithLookup is not { } needed || !image.Values.Any(value => value is RowReference) || (!needed.IsNothing && Allows(needed.Where, image))) return true;
                reasons.Add(needed.IsNothing ? needed.Reason! : "The table permissions do not allow a lookup on this new row.");
                return false;
            }

            // The row with the lookup that Portaqor fills, when as given it could not have its lookups and with it it can. Null: send it as given.
            Dictionary<string, object?>? Filled(Way way) =>
                unset is Unset.Unknown && way.Fills is { IsNothing: false } needed && values.Values.Any(value => value is RowReference) && !Allows(needed.Where, values)
                    && Owned(way, []) is { } owned && Allows(needed.Where, owned) ? owned : null;

            // With the lookup of the one permission that could be meant, when that is enough.
            Dictionary<string, object?>? Owned(Way way, List<string> reasons)
            {
                var open = candidates.Where(candidate => !values.ContainsKey(candidate.Column)).DistinctBy(candidate => (candidate.Column, candidate.Row)).ToList();
                if (open.Count > 1) reasons.Add($"Several table permissions could fill a lookup of the new row: {string.Join(", ", open.Select(candidate => $"'{candidate.Permission}' ({candidate.Column})"))}.");
                if (open is not [var only]) return null;
                if (way.Owned.FirstOrDefault(owned => owned.Filled.Column == only.Column && owned.Filled.Row == only.Row && !isTrue(owned.Question)).Question is { } closed)
                {
                    reasons.Add($"'{only.Column}': the table permissions do not allow a link to this row of '{closed.Table}'.");
                    return null;
                }

                var image = new Dictionary<string, object?>(values, StringComparer.Ordinal) { [only.Column] = only.Row };
                return Allows(way.Where, image) ? image : null;
            }
        }

        public void ThrowIfOutage()
        {
            if (Access is null) evaluations.ThrowIfOutage();
        }

        private bool Take(RowAccess access, IReadOnlyDictionary<string, object?> complete)
        {
            (Access, Values) = (access, complete);
            return true;
        }
    }
}
