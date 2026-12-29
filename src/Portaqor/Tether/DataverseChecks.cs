using Microsoft.Extensions.Hosting;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>
/// Signs in with both application users. Neither may be a System Administrator, who may do everything and also bypasses the security of columns, so a
/// mistake would have no second barrier.
/// </summary>
internal sealed class SignInCheck(IApplicationConnection dataverse, IHostEnvironment host) : IEnvironmentCheck
{
    /// <summary>The same in every environment and language, unlike the ID and the name of the role.</summary>
    private static readonly Guid AdministratorTemplate = new("627090ff-40a3-4053-8790-584edc5be201");

    public int Order => 30;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var identity = await dataverse.WhoAmIAsync(environment, cancellationToken);
        foreach (var (user, purpose) in new[] { (identity.PagesUserId, "pages"), (identity.JobsUserId, "jobs") }.DistinctBy(entry => entry.Item1))
        {
            if (!await IsAdministratorAsync(environment, user, cancellationToken)) continue;
            var text = $"The application user for {purpose} is a System Administrator. Give it the role for Portaqor and only the rights that the registrations need.";
            if (host.IsDevelopment()) report.Warning(text);
            else report.Error(text);
        }
    }

    private async Task<bool> IsAdministratorAsync(EnvironmentRuntime environment, Guid user, CancellationToken cancellationToken)
    {
        // A copy in another business unit has the same template and the same name. The name finds an administrator where the template is empty.
        var isAdministrator = RowPredicate.AnyOf(RowPredicate.Equal("roletemplateid", AdministratorTemplate), RowPredicate.Equal("name", "System Administrator"));
        // Two questions, because a join below a join inside an "or" does not work everywhere.
        RowPredicate[] ways =
        [
            RowPredicate.Related("systemuser", "systemuserid", "roleid", RowPredicate.Equal("systemuserid", user), new Intersect("systemuserroles", "roleid", "systemuserid")),
            RowPredicate.Related("teammembership", "teamid", "roleid", RowPredicate.Equal("systemuserid", user), new Intersect("teamroles", "roleid", "teamid")),
        ];
        foreach (var way in ways)
        {
            if (await dataverse.FindIdsAsync(environment, "role", RowPredicate.AllOf(isAdministrator, way), 1, DataversePurpose.Pages, cancellationToken) is not { Count: 0 }) return true;
        }

        return false;
    }
}

/// <summary>
/// Compares every table and column of the registrations with the metadata, and reports all mistakes at once. Links, stamps and access paths have more
/// rules, which the check of the permissions knows (<see cref="RegistrationReview"/>).
/// </summary>
internal sealed class NamesCheck(ITableCatalog catalog, Registrations registrations, SiteRegistry sites) : IEnvironmentCheck
{
    public int Order => 40;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var review = new MetadataReview(catalog, environment, cancellationToken);
        var registered = RuleOnRows.Registered(registrations, environment).Select(entry => entry.Data).ToList();
        await catalog.WarmAsync(environment, registered.SelectMany(TablesOf), cancellationToken);
        foreach (var data in registered.Where(data => data.Table is not null)) await review.CheckAsync(data);
        foreach (var files in registrations.Files.Values.Where(files => registered.Any(data => files.Notes.Values.Contains(data))))
            await review.FilesAsync(files);
        foreach (var catchUp in registrations.CatchUps.Values.Where(catchUp => catchUp.Sites.Any(environment.Sites.Contains)))
            await review.CatchUpAsync(catchUp);
        if (registrations.ContactCards is { } cards) await review.CardsAsync(cards);
        review.Report(report);

        foreach (var table in registrations.Stamps.Values.Select(stamp => stamp.Table))
        {
            if (await catalog.FindAsync(environment, table, cancellationToken) is not null) continue;
            // Another environment can have the table.
            var text = $"StampOriginator({table}): the table does not exist.";
            if (sites.Environments.Count == 1) report.Error(text);
            else report.Warning(text);
        }
    }

    private sealed class MetadataReview(ITableCatalog catalog, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        private readonly List<string> _mistakes = [];
        private readonly SortedSet<string> _unknown = [with(StringComparer.Ordinal)];

        public void Report(StartupReport report)
        {
            foreach (var mistake in _mistakes.Distinct(StringComparer.Ordinal)) report.Error(mistake);
            // No mistake: Dataverse refuses every change with a version when the table has none.
            if (_unknown.Count > 0) report.Warning($"The metadata does not say whether the rows of these tables have versions: {string.Join(", ", _unknown)}. If they have none, Dataverse refuses to change them.");
        }

        public async Task FilesAsync(FilesDefinition files)
        {
            var label = $"files {files.Name}";
            if (await TableAsync(label, files.Table) is not { } table || await TableAsync(label, DataRules.Notes) is not { } notes) return;
            if (!notes.TryGetColumn("objectid", out var record) || !record.Targets.Contains(table.Name)) _mistakes.Add($"{label}: '{table.Name}' has no notes. Enable attachments for this table.");
        }

        public async Task CatchUpAsync(CatchUpDefinition catchUp)
        {
            var label = $"catch-up {catchUp.Name}";
            if (await TableAsync(label, catchUp.Table) is not { } table) return;
            foreach (var column in catchUp.Reads) Readable(label, table, column);
            if (!table.TracksChanges) _mistakes.Add($"{label}: change tracking is off for '{table.Name}'. Switch it on in Dataverse.");
        }

        public async Task CardsAsync(ContactCardDefinition cards)
        {
            if (await TableAsync("ContactCards", "contact") is not { } contacts) return;
            foreach (var column in cards.Columns.Order(StringComparer.Ordinal)) Readable("ContactCards", contacts, column);
        }

        public async Task CheckAsync(DataRules data)
        {
            if (await TableAsync(data.Label, data.Table!) is not { } table) return;
            foreach (var column in data.Reads) Readable(data.Label, table, column);
            foreach (var (name, columns) in data.ReadsFrom)
            {
                if (await TableAsync(data.Label, name) is not { } joined) continue;
                foreach (var column in columns) Readable(data.Label, joined, column);
            }

            foreach (var column in data.Writes) Writable(data, table, column, onlyLookup: false);
            foreach (var column in data.Lookups.Select(link => link.Name).Concat(data.Under is { } under ? [under.Column] : [])) Writable(data, table, column, onlyLookup: true);
            foreach (var other in data.Lookups.Concat(data.Links).Select(link => link.Table).Concat(data.Under is { } parent ? [parent.Table] : [])) await TableAsync(data.Label, other);

            CheckVersions(data, table);
        }

        private void CheckVersions(DataRules data, TableInfo table)
        {
            var changes = data.Named & (Privilege.Create | Privilege.Write | Privilege.Delete);
            if (changes is Privilege.None) return;
            if (table.IsVirtual) _mistakes.Add($"{data.Label}: '{table.Name}' is a virtual table and is only read.");
            else if (table.HasVersions is false && (changes & (Privilege.Write | Privilege.Delete)) != 0)
                _mistakes.Add($"{data.Label}: rows of '{table.Name}' have no versions, so a change by somebody else would not be noticed. They are only read and created.");
            else if (table.HasVersions is null && (changes & (Privilege.Write | Privilege.Delete)) != 0)
                _unknown.Add(table.Name);
        }

        private async ValueTask<TableInfo?> TableAsync(string label, string name)
        {
            var table = await catalog.FindAsync(environment, name, cancellationToken);
            if (table is null) _mistakes.Add($"{label}: the table '{name}' does not exist, or the application user may not read its definition.");
            return table;
        }

        private void Readable(string label, TableInfo table, string column)
        {
            if (!table.TryGetColumn(column, out var info)) _mistakes.Add($"{label}: '{table.Name}' has no column '{column}'.");
            else if (!info.CanRead || info.Kind is ColumnKind.Other) _mistakes.Add($"{label}: the column '{column}' of '{table.Name}' has a type that cannot be read.");
        }

        private void Writable(DataRules data, TableInfo table, string column, bool onlyLookup)
        {
            if (!table.TryGetColumn(column, out var info)) _mistakes.Add($"{data.Label}: '{table.Name}' has no column '{column}'.");
            // A wrong kind of declaration is a mistake that the check of the permissions explains.
            else if (onlyLookup != info.Kind is ColumnKind.Lookup) return;
            else if (info.Kind is ColumnKind.Other || !(data.Target is TargetKind.Create ? info.CanCreate : info.CanUpdate))
                _mistakes.Add($"{data.Label}: the column '{column}' of '{table.Name}' cannot be written.");
        }
    }

    private static IEnumerable<string> TablesOf(DataRules data) => new[] { data.Table, data.Under?.Table }.OfType<string>().Concat(data.ReadsFrom.Keys).Concat(data.Lookups.Concat(data.Links).Select(link => link.Table));
}
