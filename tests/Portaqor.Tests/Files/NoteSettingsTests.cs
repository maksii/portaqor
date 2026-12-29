using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Configuration;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.Tests.Files;

/// <summary>What staff are told about the settings outside Portaqor that decide about notes.</summary>
public sealed class NoteSettingsTests
{
    [Fact]
    public async Task A_site_named_like_its_environment_keeps_the_warnings_of_both()
    {
        // The environment is called "main" unless it has another name, and a portal may be called the same.
        var model = TestModel.Create(
            p => p.Files("case.files", "smp_case").Allow(Rule.SignedIn()).Notes(Rule.SignedIn()).Can(FileActions.All).Accepts(25, ".pdf"),
            null, ("Portaqor:Site:Name", "main")).Require();
        var notices = new Notices(NullLogger<Notices>.Instance);
        var settings = new NoteSettings(new SmallEnvironment(), new SiteSettingReader(new SmallEnvironment(), new OldPortal()), model.Registrations, notices, TimeProvider.System);
        var site = model.Sites.Find("main")!;
        Assert.Equal(site.Name, site.Environment.Name);

        await settings.LimitsAsync(site.Environment, TestContext.Current.CancellationToken);
        var warnings = notices.Current.Count;
        Assert.NotEqual(0, warnings);
        Assert.Equal(NoteSettings.DefaultMarker, await settings.MarkerAsync(site, TestContext.Current.CancellationToken));

        Assert.Equal(warnings, notices.Current.Count);
    }

    /// <summary>An environment that takes less than the operation accepts, and a site without a setting for the marker.</summary>
    private sealed class SmallEnvironment : IApplicationConnection
    {
        public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Row>>(query.Root.Name == "organization"
                ? [new Row("organization", Guid.NewGuid(), new Dictionary<string, object?> { ["maxuploadfilesize"] = 1024 * 1024, ["blockedattachments"] = "exe", ["blockedmimetypes"] = "", ["allowedmimetypes"] = "" })]
                : []);

        public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Row>?> FindRowsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindIdsAsync(EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ChangePage> ReadChangesAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class OldPortal : ITableCatalog
    {
        public ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken) => ValueTask.FromResult<TableInfo?>(
            table == "adx_sitesetting"
                ? new TableInfo
                {
                    Name = table, EntitySet = "adx_sitesettings", PrimaryKey = "adx_sitesettingid", PrimaryName = "adx_name", TypeCode = 10000, HasVersions = true,
                    TracksChanges = false, IsVirtual = false, Lookups = [], ManyToMany = System.Collections.Frozen.FrozenDictionary<string, ManyToManyRelationship>.Empty, Columns = System.Collections.Frozen.FrozenDictionary<string, ColumnInfo>.Empty,
                }
                : null);
    }
}
