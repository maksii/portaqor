using System.Collections.Concurrent;
using System.Collections.Frozen;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Files;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>A rule about the rows of a table, of a registration or of a row that it links.</summary>
internal sealed record RuleOnRows(string Table, Rule Rule, DataRules Data, IReadOnlyList<SiteRuntime> Sites)
{
    /// <summary>All of them that some site of the environment uses.</summary>
    public static IEnumerable<RuleOnRows> In(Registrations registrations, EnvironmentRuntime environment) =>
        from entry in Registered(registrations, environment)
        where entry.Data.Table is not null
        from used in RulesOf(entry.Data)
        select new RuleOnRows(used.Table, used.Rule, entry.Data, entry.Sites);

    /// <summary>The rule of a registration and those of the rows that it links, each with the table it is about.</summary>
    public static IEnumerable<(string? Table, Rule Rule)> RulesOf(DataRules data) =>
        data.Lookups.Concat(data.Links).Select(link => ((string?)link.Table, link.Rule)).Prepend((data.Table, data.Rule));

    /// <summary>All rules that some site of the environment uses, also those that are about no row.</summary>
    public static IEnumerable<(DataRules Data, IReadOnlyList<SiteRuntime> Sites)> Registered(Registrations registrations, EnvironmentRuntime environment) =>
        from entry in Everywhere(registrations)
        let sites = (IReadOnlyList<SiteRuntime>)[.. environment.Sites.Where(entry.Sites.Contains)]
        where sites.Count > 0
        select (entry.Data, sites);

    /// <summary>All rules of all registrations, with the sites on which each is used.</summary>
    public static IEnumerable<(DataRules Data, IEnumerable<SiteRuntime> Sites)> Everywhere(Registrations registrations)
    {
        var calls = registrations.Calls.SelectMany(call => (call is JobDefinition job ? [job.Start, job.Watch, job.Cancel, .. job.Inputs.Values.Select(input => input.Rules)] : new[] { call.Data })
            .Select(data => (Data: data, Sites: call.Sites.AsEnumerable())));
        var scopes = registrations.Scopes.Values.Select(scope => (scope.Data, Sites: scope.Sites.Union(scope.SharedWith)));
        // The rules for notes run on the sites of the operations that were made for them.
        var notes = registrations.Files.Values.SelectMany(files => files.Notes.Select(entry =>
            (Data: entry.Value, Sites: registrations.Operations.Values.Where(operation => operation.Name == FileOperationDefinitions.NameOf(files, entry.Key)).SelectMany(operation => operation.Sites))));
        return calls.Concat(scopes.Select(entry => (entry.Data, Sites: entry.Sites))).Concat(notes);
    }
}

/// <summary>
/// Columns and relationships that decide about access, over all sites of an environment. Whoever may write one could move a
/// row to where he has no rights, or give rights to somebody. Such a write needs <c>ChangesAccess</c>.
/// </summary>
internal sealed class AccessColumns(AccessFacts facts, BaselineCompiler baseline, ITableCatalog catalog, Registrations registrations)
{
    /// <summary>
    /// Tables of the system that disappear with a row and that nobody misses. Notes and activities are not here: they are content.
    /// </summary>
    private static readonly FrozenSet<string> SystemTables = FrozenSet.Create(
        StringComparer.Ordinal,
        "asyncoperation", "bulkdeletefailure", "duplicaterecord", "fileattachment", "mailboxtrackingfolder", "postfollow", "postregarding", "postrole",
        "principalobjectattributeaccess", "processsession", "syncerror", "userentityinstancedata");

    private readonly ConcurrentDictionary<EnvironmentRuntime, Computed> _computed = new();

    /// <summary>What each column decides, such as <c>the table permission "Own cases" of the site "customers"</c>. By table and name.</summary>
    /// <exception cref="PortaqorException">A site cannot be read, so nobody knows its columns.</exception>
    public async ValueTask<IReadOnlyDictionary<(string Table, string Name), string>> OfAsync(EnvironmentRuntime environment, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var models = new SiteModel[environment.Sites.Count];
        for (var i = 0; i < models.Length; i++) models[i] = (await facts.SiteAsync(environment.Sites[i], maxAge, purpose, cancellationToken)).Value;
        // A site that was read again is another object, also when nothing has changed.
        if (_computed.TryGetValue(environment, out var known) && known.Models.SequenceEqual(models)) return known.Columns;

        var columns = new Dictionary<(string, string), string>
        {
            [("contact", "parentcustomerid")] = "the account of a contact",
            [("contact", "statecode")] = "whether a contact is active",
            [("contact", "emailaddress1")] = "the sign-in of a contact",
            [("contact", "mobilephone")] = "the sign-in of a contact",
        };
        // A portal can have permissions on more than a hundred tables, and each one alone is a request.
        await catalog.WarmAsync(
            environment, models.SelectMany(model => model.Permissions.Values.Where(permission => permission.Counts).SelectMany(permission => BaselineCompiler.TablesOfSources(model, permission))), cancellationToken);
        foreach (var model in models)
        {
            foreach (var permission in model.Permissions.Values.Where(permission => permission.Counts))
            {
                foreach (var source in await baseline.SourcesAsync(model, permission, cancellationToken))
                    columns.TryAdd(source, $"the table permission '{permission.Name}' of the site '{model.Site.Name}'");
            }
        }

        foreach (var name in registrations.AccessPaths.Keys)
        {
            if ((await facts.PathAsync(environment, name, cancellationToken)).Path is not { } path) continue;
            foreach (var level in path.Levels)
            {
                foreach (var source in level.Where.Select(condition => (level.Link.Own.Name, condition.Column)).Append(level.Link.Source)
                    .Concat(level.Hierarchy is { } hierarchy ? [(level.Link.Own.Name, hierarchy)] : [])) columns.TryAdd(source, $"the access path '{name}'");
            }
        }

        foreach (var used in RuleOnRows.In(registrations, environment))
        {
            foreach (var custom in used.Rule.SelfAndParts().OfType<CustomRule>())
            {
                foreach (var column in custom.DecidesBy) columns.TryAdd((used.Table, column), $"{custom.Evaluator.Name} in {used.Data.Label}");
            }
        }

        _computed[environment] = new Computed(models, columns);
        return columns;
    }

    /// <summary>What a column decides, or null when it decides nothing.</summary>
    /// <remarks><c>name</c>: A column of the table, or a many-to-many relationship, which belongs to both of its tables.</remarks>
    public static string? Decides(IReadOnlyDictionary<(string Table, string Name), string> columns, TableInfo table, string name)
    {
        if (name == "ownerid") return "the owner, and with it the rights of staff";
        if (columns.TryGetValue((table.Name, name), out var what)) return what;
        return table.ManyToMany.TryGetValue(name, out var many) && (columns.TryGetValue((many.FirstTable, name), out what) || columns.TryGetValue((many.SecondTable, name), out what)) ? what : null;
    }

    /// <summary>
    /// What else changes when a row of the table is deleted, or null: rows of other tables are deleted with it, or lose a lookup that decides about
    /// access.
    /// </summary>
    public static string? RemovedWith(IReadOnlyDictionary<(string Table, string Name), string> columns, TableInfo table)
    {
        var children = table.Lookups.Where(link => link.ReferencedTable == table.Name && !SystemTables.Contains(link.Table)).ToList();
        var deleted = children.Where(link => link.CascadesDelete).Select(link => link.Table).Distinct().Order(StringComparer.Ordinal).ToList();
        if (deleted.Count > 0) return $"rows of {string.Join(", ", deleted)} are deleted with it";
        return children.FirstOrDefault(link => columns.ContainsKey((link.Table, link.Column))) is { } emptied
            ? $"'{emptied.Column}' of '{emptied.Table}' can become empty, which is used by {columns[(emptied.Table, emptied.Column)]}" : null;
    }

    private sealed record Computed(SiteModel[] Models, IReadOnlyDictionary<(string Table, string Name), string> Columns);
}
