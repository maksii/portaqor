using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Compares the registrations with the metadata and the permissions of an environment. The start stops at what it finds; later, when an administrator
/// has changed the permissions, staff get a notice and the write is refused when it comes.
/// </summary>
internal sealed class RegistrationReview(AccessFacts facts, AccessColumns columns, Registrations registrations, ITableCatalog catalog, Notices notices)
{
    /// <summary>Mistakes that the metadata shows: links, access paths and stamps. They cannot change while the service runs.</summary>
    public async Task<List<string>> MistakesAsync(EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var mistakes = new List<string>();
        var used = RuleOnRows.In(registrations, environment).ToList();
        await CheckLinksAsync(environment, mistakes, cancellationToken);

        foreach (var (table, column, label) in used.SelectMany(rule => rule.Rule.SelfAndParts().OfType<CustomRule>().SelectMany(custom => custom.DecidesBy.Select(column => (rule.Table, column, rule.Data.Label)))).Distinct())
        {
            if (await catalog.FindAsync(environment, table, cancellationToken) is { } info && !info.Columns.ContainsKey(column)) mistakes.Add($"{label}: the evaluator decides by '{column}', which '{table}' does not have.");
        }

        foreach (var (data, _) in RuleOnRows.Registered(registrations, environment))
        {
            foreach (var (own, rule) in RuleOnRows.RulesOf(data))
            {
                foreach (var part in rule.SelfAndParts()) await RowPartAsync(environment, data.Label, own, part, mistakes, cancellationToken);
            }
        }

        var paths = used.SelectMany(rule => rule.Rule.SelfAndParts().OfType<PathRule>()).Select(path => path.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in registrations.AccessPaths.Keys.Where(name => paths.Contains(name) || (environment.Primary && !IsUsedAnywhere(name))))
            mistakes.AddRange((await facts.PathAsync(environment, name, cancellationToken)).Problems);

        await CheckStampsAsync(environment, (name, table, column) =>
        {
            if (OriginatorStamp.Problem(table, column) is { } problem) mistakes.Add($"StampOriginator({name}): {problem}");
        }, cancellationToken);

        return [.. mistakes.Distinct(StringComparer.Ordinal)];
    }

    private async Task CheckLinksAsync(EnvironmentRuntime environment, List<string> mistakes, CancellationToken cancellationToken)
    {
        foreach (var (data, _) in RuleOnRows.Registered(registrations, environment))
        {
            // Whether tables and columns exist at all is the check before this one.
            if (data.Table is not { } name || await catalog.FindAsync(environment, name, cancellationToken) is not { } table) continue;
            foreach (var column in data.Writes.Where(column => table.TryGetColumn(column, out var info) && info.Kind is ColumnKind.Lookup))
                mistakes.Add($"{data.Label}: '{column}' is a lookup. Declare it with Lookup and not with Writes, so that both rows are checked.");
            foreach (var link in data.Lookups.Where(link => !PointsTo(table, link.Name, link.Table))) mistakes.Add($"{data.Label}: '{link.Name}' of '{name}' is no lookup to '{link.Table}'.");
            if (data.Under is { } under && !PointsTo(table, under.Column, under.Table)) mistakes.Add($"{data.Label}: '{under.Column}' of '{name}' is no lookup to '{under.Table}'.");
            foreach (var link in data.Links.Where(link => !Connects(table, link.Name, link.Table)))
                mistakes.Add($"{data.Label}: '{link.Name}' is no many-to-many relationship between '{name}' and '{link.Table}'. For a lookup use Lookup.");
        }
    }

    /// <summary>
    /// Reads the tables of the permissions that reach a registered table, so that the first calls do not wait for one after the other. Nothing depends on
    /// it: what is missing is read when it is needed.
    /// </summary>
    public async Task WarmAsync(EnvironmentRuntime environment, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var used = RuleOnRows.In(registrations, environment).Where(rule => rule.Rule.Contains<BaselineRule>()).ToList();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in environment.Sites)
        {
            var model = (await facts.SiteAsync(site, maxAge, DataversePurpose.Pages, cancellationToken)).Value;
            foreach (var table in used.Where(rule => rule.Sites.Contains(site)).SelectMany(rule => rule.Data.Under is { } under ? [rule.Table, under.Table] : new[] { rule.Table }).Distinct())
                tables.UnionWith(BaselineCompiler.TablesOfChains(model, table));
        }

        await catalog.WarmAsync(environment, tables, cancellationToken);
    }

    /// <summary>
    /// Registrations that could change access without saying so. It depends on the permissions of all sites, so it is asked again with
    /// each refresh.
    /// </summary>
    public async Task<List<string>> AccessChangesAsync(EnvironmentRuntime environment, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        // Which columns decide depends on the tables of all permissions of all sites. A host that writes none of them does not need to know.
        if (registrations.Stamps.Count == 0 && !RuleOnRows.Registered(registrations, environment).Any(entry => MayChangeAccess(entry.Data))) return [];
        var found = new List<string>();
        var decide = await columns.OfAsync(environment, maxAge, DataversePurpose.Pages, cancellationToken);
        foreach (var (data, _) in RuleOnRows.Registered(registrations, environment))
        {
            if (data.Table is not { } name || await catalog.FindAsync(environment, name, cancellationToken) is not { } table) continue;
            foreach (var written in Unconfirmed(data).Distinct())
            {
                if (AccessColumns.Decides(decide, table, written) is { } what) found.Add($"{data.Label}: '{written}' of '{name}' decides about access ({what}). When that is intended, name it in ChangesAccess.");
            }

            if (DeletesUnconfirmed(data) && AccessColumns.RemovedWith(decide, table) is { } more) found.Add($"{data.Label}: {more}. When that is intended, add DeletesChildRows.");
        }

        await CheckStampsAsync(environment, (name, table, column) =>
        {
            if (AccessColumns.Decides(decide, table, column) is { } what) found.Add(OriginatorStamp.Decides(name, column, what));
        }, cancellationToken);

        return [.. found.Distinct(StringComparer.Ordinal)];
    }

    private async Task CheckStampsAsync(EnvironmentRuntime environment, Action<string, TableInfo, string> check, CancellationToken cancellationToken)
    {
        foreach (var stamp in registrations.Stamps.Values)
        {
            if (await catalog.FindAsync(environment, stamp.Table, cancellationToken) is not { } table) continue;
            foreach (var column in new[] { stamp.OnCreate, stamp.OnUpdate }.OfType<string>().Distinct())
                check(stamp.Table, table, column);
        }
    }

    /// <summary>Tells staff what a refresh has shown.</summary>
    public async Task NoteAsync(EnvironmentRuntime environment, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        notices.Set($"access/{environment.Name}", await AccessChangesAsync(environment, maxAge, cancellationToken), environment);
        var used = RuleOnRows.Registered(registrations, environment).SelectMany(entry => RuleOnRows.RulesOf(entry.Data).SelectMany(used => used.Rule.SelfAndParts()).OfType<RolesRule>()
            .SelectMany(rule => entry.Sites.SelectMany(site => rule.Names.Select(name => (site, name, entry.Data.Label))))).Distinct().ToLookup(entry => entry.site);
        foreach (var site in environment.Sites)
        {
            var model = (await facts.SiteAsync(site, maxAge, DataversePurpose.Pages, cancellationToken)).Value;
            var names = model.Roles.Values.Where(role => role.IsActive).Select(role => role.Name).ToHashSet(StringComparer.Ordinal);
            notices.Set($"roles/{site.Name}", [.. used[site].Where(entry => !names.Contains(entry.name)).Select(entry => $"{entry.Label} asks for the web role '{entry.name}', which is not an active role of this site.")], site.Environment, site);
        }
    }

    private static bool MayChangeAccess(DataRules data) => data.Table is not null && (Unconfirmed(data).Any() || DeletesUnconfirmed(data));

    /// <summary>What a handler may write without <c>ChangesAccess</c>.</summary>
    private static IEnumerable<string> Unconfirmed(DataRules data) =>
        data.Writes.Concat(data.Lookups.Concat(data.Links).Select(link => link.Name)).Where(written => !data.ChangesAccess.Contains(written));

    private static bool DeletesUnconfirmed(DataRules data) => data.Named.HasFlag(Privilege.Delete) && !data.DeletesChildRows;

    private bool IsUsedAnywhere(string path) => RuleOnRows.Everywhere(registrations).SelectMany(entry => RuleOnRows.RulesOf(entry.Data))
        .SelectMany(used => used.Rule.SelfAndParts()).OfType<PathRule>().Any(rule => rule.Name == path);

    /// <summary>Conditions on rows, and rows that somebody may create, against the metadata.</summary>
    private async Task RowPartAsync(EnvironmentRuntime environment, string label, string? own, Rule part, List<string> mistakes, CancellationToken cancellationToken)
    {
        var (name, conditions) = part switch
        {
            WhereRule where => (own, where.Conditions),
            WhereRowRule where => (where.Table, where.Conditions),
            MayCreateRule create => (create.Table, []),
            _ => (null, []),
        };
        if (name is null) return;
        if (await catalog.FindAsync(environment, name, cancellationToken) is not { } table)
        {
            // Whether the table of a registration exists is the check before this one.
            if (name != own) mistakes.Add($"{label}: {part}: the table '{name}' does not exist.");
            return;
        }

        foreach (var condition in conditions) AccessPathCompiler.Condition(table, condition, $"{label}: {part}", mistakes);
        if (part is not MayCreateRule { Lookup: { } lookup } || own is null) return;
        if (!table.TryGetColumn(lookup, out var column) || column.Kind is not ColumnKind.Lookup || !column.Targets.Contains(own)) mistakes.Add($"{label}: {part}: '{lookup}' of '{name}' is no lookup to '{own}'.");
    }

    private static bool PointsTo(TableInfo table, string column, string target) => !table.TryGetColumn(column, out var info) || (info.Kind is ColumnKind.Lookup && info.Targets.Contains(target));

    private static bool Connects(TableInfo table, string relationship, string other) =>
        table.ManyToMany.TryGetValue(relationship, out var many) && (many.FirstTable == other || many.SecondTable == other);
}
