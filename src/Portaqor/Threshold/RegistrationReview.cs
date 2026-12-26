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

        foreach (var (table, column, label) in used.SelectMany(rule => rule.Rule.SelfAndParts().OfType<CustomRule>().SelectMany(custom => custom.DecidesBy.Select(column => (rule.Table, column, rule.Data.Label)))).Distinct())
        {
            if (await catalog.FindAsync(environment, table, cancellationToken) is { } info && !info.Columns.ContainsKey(column)) mistakes.Add($"{label}: the evaluator decides by '{column}', which '{table}' does not have.");
        }

        var paths = used.SelectMany(rule => rule.Rule.SelfAndParts().OfType<PathRule>()).Select(path => path.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in registrations.AccessPaths.Keys.Where(name => paths.Contains(name) || (environment.Primary && !IsUsedAnywhere(name))))
            mistakes.AddRange((await facts.PathAsync(environment, name, cancellationToken)).Problems);

        foreach (var stamp in registrations.Stamps.Values)
        {
            if (await catalog.FindAsync(environment, stamp.Table, cancellationToken) is not { } table) continue;
            foreach (var column in new[] { stamp.OnCreate, stamp.OnUpdate }.OfType<string>().Distinct())
            {
                if (OriginatorStamp.Problem(table, column) is { } problem) mistakes.Add($"StampOriginator({stamp.Table}): {problem}");
            }
        }

        return [.. mistakes.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Registrations that could change access without saying so. It depends on the permissions of all sites, so it is asked again with
    /// each refresh.
    /// </summary>
    public async Task<List<string>> AccessChangesAsync(EnvironmentRuntime environment, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        var decide = await columns.OfAsync(environment, maxAge, DataversePurpose.Pages, cancellationToken);
        foreach (var (data, _) in RuleOnRows.Registered(registrations, environment))
        {
            if (data.Table is not { } name || await catalog.FindAsync(environment, name, cancellationToken) is not { } table) continue;
            foreach (var written in data.Writes.Concat(data.Lookups.Select(link => link.Name)).Concat(data.Links.Select(link => link.Name)).Distinct().Where(written => !data.ChangesAccess.Contains(written)))
            {
                if (AccessColumns.Decides(decide, table, written) is { } what) found.Add($"{data.Label}: '{written}' of '{name}' decides about access ({what}). When that is intended, name it in ChangesAccess.");
            }

            if (data.Named.HasFlag(Privilege.Delete) && !data.DeletesChildRows && AccessColumns.RemovedWith(decide, table) is { } more) found.Add($"{data.Label}: {more}. When that is intended, add DeletesChildRows.");
        }

        foreach (var stamp in registrations.Stamps.Values)
        {
            if (await catalog.FindAsync(environment, stamp.Table, cancellationToken) is not { } table) continue;
            foreach (var column in new[] { stamp.OnCreate, stamp.OnUpdate }.OfType<string>().Distinct())
            {
                if (AccessColumns.Decides(decide, table, column) is { } what) found.Add(OriginatorStamp.Decides(stamp.Table, column, what));
            }
        }

        return [.. found.Distinct(StringComparer.Ordinal)];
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

    private bool IsUsedAnywhere(string path) => RuleOnRows.Everywhere(registrations).SelectMany(entry => RuleOnRows.RulesOf(entry.Data))
        .SelectMany(used => used.Rule.SelfAndParts()).OfType<PathRule>().Any(rule => rule.Name == path);

    private static bool PointsTo(TableInfo table, string column, string target) => !table.TryGetColumn(column, out var info) || (info.Kind is ColumnKind.Lookup && info.Targets.Contains(target));

    private static bool Connects(TableInfo table, string relationship, string other) =>
        table.ManyToMany.TryGetValue(relationship, out var many) && (many.FirstTable == other || many.SecondTable == other);
}
