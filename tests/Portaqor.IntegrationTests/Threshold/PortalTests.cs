using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Portaqor.Definitions;
using Portaqor.IntegrationTests.Admin;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Compares the baseline with the simulated portals of the sample environment, which read the same rows and decide in their own way.
/// Each contact must see the same rows, including comments reached through an inherited role.
/// </summary>
[Collection(MirageGroup.Name)]
public partial class PortalTests(MirageFixture mirage) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
    private readonly ConcurrentDictionary<(string Contact, string Portal), (string Cookie, string Token)> _signedIn = [];

    /// <summary>What "suppliers" is set to. Null keeps the default, <c>Application</c>; <see cref="PortalUserPortalTests"/> runs all of it again.</summary>
    protected virtual string? ActAs => null;

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

    private AccessWorld Over(MirageEnvironment environment, Dictionary<string, string?>? settings = null)
    {
        var all = settings ?? [];
        if (ActAs is { } actAs) all["Portaqor:Sites:suppliers:ActAs"] = actAs;
        return AccessWorld.Over(environment, settings: all);
    }

    private static Guid Case(int n) => new($"ca5e0000-0000-4000-8000-{n:x12}");

    private static Guid Account(int n) => new($"0a000000-0000-4000-8000-{n:x12}");

    private static string Names(IEnumerable<Guid> rows) => string.Join(' ', rows.Order());

    // ------------------------------------------------------------------------------------------------ reads

    /// <summary>Every contact, portal and table: standard and enhanced data model, standard and enhanced authorization, on one Dataverse.</summary>
    [Fact]
    public async Task Every_contact_reads_what_the_portal_shows_and_never_more()
    {
        string[] tables = ["smp_case", "smp_workorder", "smp_order", "smp_comment", "smp_location", "smp_tag", "smp_import", "contact", "account"];
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        var report = await world.CheckAsync();
        Assert.True(report.Errors.Count == 0, string.Join('\n', report.Errors));
        var seen = 0;
        var wrong = new ConcurrentQueue<string>();
        try
        {
            await Parallel.ForEachAsync(environment.Main.Contacts, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = AccessWorld.Token }, async (contact, token) =>
            {
                foreach (var portal in environment.Main.Portals.Keys)
                {
                    // The first visit makes the user in Dataverse, and he has to be there before Portaqor looks.
                    if (contact.Key != "farid" && portal == "suppliers") await environment.MapUserAsync(contact.Key, portal, website: true);
                    foreach (var table in tables)
                    {
                        HashSet<Guid> theirs = [];
                        if (contact.Key != "farid")
                        {
                            using var response = await SendAsync(environment, contact.Key, portal, HttpMethod.Get, $"{table}s?$select={table}id");
                            // A table without any permission is refused as a whole.
                            if (response.IsSuccessStatusCode) theirs = [.. (await response.Content.ReadFromJsonAsync<JsonNode>(token))!["value"]!.AsArray().Select(row => (Guid)row![$"{table}id"]!)];
                        }

                        var ours = await world.ListAsync(contact.Value, table: table, site: portal) ?? [];
                        Interlocked.Add(ref seen, ours.Count);
                        if (!ours.SetEquals(theirs)) wrong.Enqueue($"{contact.Key} on {portal}, {table}: portal {Names(theirs)}; Portaqor {Names(ours)}");
                    }
                }
            });
        }
        finally
        {
            // Everybody has a user on "suppliers" now.
            await environment.ResetAsync();
        }

        Assert.True(wrong.IsEmpty, string.Join('\n', wrong));
        Assert.InRange(seen, 150, int.MaxValue);
    }

    /// <summary>
    /// Invented permissions over the tables of the sample, up to four levels deep. The simulated Dataverse runs the queries that Portaqor makes of them, as a
    /// list and for single rows. This process follows the same permissions from row to row, in a second way.
    /// </summary>
    [Fact]
    public async Task Generated_permissions_give_the_same_rows_in_a_query_and_in_memory()
    {
        string[] names = ["smp_case", "smp_workorder", "smp_comment", "smp_order", "smp_location", "account", "contact"];
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        var (catalog, dataverse, runtime) = (world.Get<ITableCatalog>(), world.Get<IApplicationConnection>(), world.Environment());
        var tables = new Dictionary<string, TableInfo>();
        foreach (var name in names) tables.Add(name, (await catalog.FindAsync(runtime, name, AccessWorld.Token))!);
        var links = tables.Values.SelectMany(own => own.Lookups.Select(link => (Own: own.Name, Name: link.Name, Up: link.Table == own.Name ? link.ReferencedTable : link.Table))
            .Concat(own.ManyToMany.Values.Select(many => (Own: own.Name, many.Name, Up: many.FirstTable == own.Name ? many.SecondTable : many.FirstTable)))).Where(link => tables.ContainsKey(link.Up)).Distinct().ToLookup(link => link.Own);
        var rows = new Dictionary<string, IReadOnlyList<Row>>();
        foreach (var table in tables.Values) rows.Add(table.Name, await dataverse.QueryAsync(runtime, FetchQuery.From(table.Name).Select([.. table.Columns.Values.Where(column => column.Name == table.PrimaryKey || (column.CanRead && column.Kind is ColumnKind.Lookup)).Select(column => column.Name)]), DataversePurpose.Pages, AccessWorld.Token));
        foreach (var many in tables.Values.SelectMany(table => table.ManyToMany.Values).Where(many => tables.ContainsKey(many.FirstTable) && tables.ContainsKey(many.SecondTable)).DistinctBy(many => many.Table))
            rows.Add(many.Table, await dataverse.QueryAsync(runtime, FetchQuery.From(many.Table).Select(many.FirstColumn, many.SecondColumn), DataversePurpose.Pages, AccessWorld.Token));

        var compiler = new BaselineCompiler(catalog, new RecordFilterParser(catalog));
        var role = Guid.CreateVersion7();
        var childRole = Guid.CreateVersion7();
        var (some, deep, wrong) = (0, 0, new List<string>());
        foreach (var seed in Enumerable.Range(1, 300).Append(Random.Shared.Next(1000, int.MaxValue)))
        {
            var random = new Random(seed);
            var leaf = names[random.Next(names.Length)];
            var chains = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Chain(random, leaf).ToList()).ToList();
            var site = new SiteModel(world.Runtime("customers"), SiteStorage.Standard, null,
                [new WebRole(role, "Agent", true, false, false), new WebRole(childRole, "Member", true, false, false)],
                [.. chains.SelectMany(chain => chain)], false);
            var contact = random.GetItems([.. rows["contact"]], 1)[0];
            var (where, _) = await compiler.CompileAsync(site, contact.Id, Id(contact, "parentcustomerid"), [role], leaf, Privilege.Read, null, AccessWorld.Token);
            // A permission that is the parent of another one also counts for itself.
            var expected = chains.SelectMany(chain => Enumerable.Range(0, chain.Count).Where(level => chain[level].Table == leaf).SelectMany(level => Allowed(chain, level, contact))).ToHashSet();
            if (where is RowPredicate.NoRow)
            {
                if (expected.Count > 0) wrong.Add($"Seed {seed}, {leaf}: expected {Names(expected)}, and no permission counts.");
                continue;
            }

            var found = await dataverse.FindIdsAsync(runtime, leaf, where, 500, DataversePurpose.Pages, AccessWorld.Token);
            var one = rows[leaf][random.Next(rows[leaf].Count)].Id;
            var single = await dataverse.FindIdsAsync(runtime, leaf, RowPredicate.AllOf(RowPredicate.Equal(tables[leaf].PrimaryKey, one), where), 2, DataversePurpose.Pages, AccessWorld.Token);
            if (!expected.SetEquals(found!) || expected.Contains(one) != single!.Contains(one)) wrong.Add($"Seed {seed}, {leaf}: expected {Names(expected)}, list {Names(found!)}, row {one} {single!.Count}");
            if (expected.Count > 0 && expected.Count < rows[leaf].Count) some++;
            if (where.HasNestedLinks()) deep++;
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
        Assert.True(some >= 60 && deep >= 60, $"{some} models with some of the rows, {deep} with joins below joins");

        IEnumerable<TablePermission> Chain(Random random, string table)
        {
            var id = Guid.CreateVersion7();
            for (var level = 1; ; level++)
            {
                var ways = links[table].ToList();
                var scope = level < 4 && ways.Count > 0 && random.Next(3) > 0 ? PermissionScope.Parent
                    : table == "contact" && random.Next(2) == 0 ? PermissionScope.Self : random.Next(2) == 0 ? PermissionScope.Contact : PermissionScope.Account;
                var way = scope switch
                {
                    PermissionScope.Parent => ways[random.Next(ways.Count)],
                    PermissionScope.Self => default,
                    _ => ways.Where(way => way.Up == (scope is PermissionScope.Contact ? "contact" : "account")).OrderBy(_ => random.Next()).FirstOrDefault(),
                };
                var parent = scope is PermissionScope.Parent ? Guid.CreateVersion7() : (Guid?)null;
                yield return new TablePermission
                {
                    Id = id, Name = $"level {level}", IsActive = true, Table = table, Privileges = Privilege.Read,
                    Scope = scope, Relationship = way.Name, Parent = parent, Roles = [parent is null ? role : childRole],
                };
                if (parent is null) yield break;
                (id, table) = (parent.Value, way.Up);
            }
        }

        HashSet<Guid> Allowed(List<TablePermission> chain, int level, Row contact)
        {
            var permission = chain[level];
            if (permission.Scope is PermissionScope.Self) return [contact.Id];
            var (up, ids) = permission.Scope switch
            {
                PermissionScope.Contact => ("contact", [contact.Id]),
                PermissionScope.Account => ("account", Id(contact, "parentcustomerid") is { } account ? [account] : []),
                _ => (chain[level + 1].Table, Allowed(chain, level + 1, contact)),
            };
            var above = rows[up].Where(row => ids.Contains(row.Id)).ToList();
            return [.. rows[permission.Table].Where(row => above.Any(other => Belongs(row, other, permission.Table, up, permission.Relationship))).Select(row => row.Id)];
        }

        bool Belongs(Row row, Row above, string own, string up, string? relationship)
        {
            if (tables[own].ManyToMany.Values.FirstOrDefault(many => many.Name == relationship) is { } many)
            {
                var (mine, other) = many.FirstTable == own ? (many.FirstColumn, many.SecondColumn) : (many.SecondColumn, many.FirstColumn);
                return rows[many.Table].Any(link => Id(link, mine) == row.Id && Id(link, other) == above.Id);
            }

            if (tables[own].Lookups.FirstOrDefault(link => link.Name == relationship) is not { } lookup) return false;
            return lookup.Table == own && lookup.ReferencedTable == up ? Id(row, lookup.Column) == above.Id : Id(above, lookup.Column) == row.Id;
        }

        static Guid? Id(Row row, string column) => row.Values.GetValueOrDefault(column) switch { Guid id => id, RowReference reference => reference.Id, _ => null };
    }

    /// <summary>"Coordinator" exists on both portals and means something else on each.</summary>
    [Fact]
    public async Task The_same_contact_has_other_rights_on_another_portal()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        Guid dario = environment.Main.Contacts["dario"], ada = environment.Main.Contacts["ada"];
        Assert.Empty((await world.ListAsync(dario, site: "customers"))!);
        Assert.Equal([Case(1), Case(2), Case(7)], (await world.ListAsync(dario, site: "partners"))!);
        Assert.Equal(5, (await world.ListAsync(dario, table: "smp_workorder", site: "customers"))!.Count);
        Assert.Equal(2, (await world.ListAsync(dario, table: "smp_workorder", site: "partners"))!.Count);
        foreach (var (contact, site, may) in new[] { (dario, "customers", true), (dario, "partners", true), (ada, "customers", false), (ada, "partners", false) })
            Assert.Equal(may, await world.MayAsync(Privilege.Read, contact, Case(1), Rule.Roles("Coordinator"), site: site));

        // Ada manages the cases of her account on one portal and has only her own on the other.
        Assert.True(await world.MayAsync(Privilege.Delete, ada, Case(2), site: "customers"));
        Assert.False(await world.MayAsync(Privilege.Read, ada, Case(2), site: "partners"));
        foreach (var privilege in new[] { Privilege.Read, Privilege.Write, Privilege.Delete }) Assert.False(await world.MayAsync(privilege, ada, Case(4), site: "customers"));
    }

    // ------------------------------------------------------------------------------------------------ access paths

    /// <summary>Expected by hand from the people of the sample: a tree of accounts with an inactive one inside, grants with dates, states and roles.</summary>
    [Fact]
    public async Task The_access_table_of_the_sample_gives_its_expected_answers()
    {
        const string Counts = "statecode = 0 | smp_validfrom is null or smp_validfrom <= now | smp_validuntil is null or smp_validuntil > now";
        var settings = PathTests.Settings("view", "read", $"smp_access via smp_granteecontactid | {Counts} | smp_role in [192350000, 192350001, 192350002, 192350003, 192350004]", "account via smp_scopeaccountid+", "smp_case via smp_accountid");
        foreach (var (key, value) in PathTests.Settings("manage", "read write", $"smp_access via smp_granteecontactid | {Counts} | smp_role in [192350001, 192350002]", "account via smp_scopeaccountid+", "smp_case via smp_accountid"))
            settings[key] = value;
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment, settings);
        Assert.Empty((await world.CheckAsync()).Errors);
        (string Contact, int[] Seen, int[] Managed)[] expected =
        [
            ("elin", [1, 2, 3, 5, 6, 7], [1, 2, 3, 7]), ("petra", [1, 2, 3, 4, 7, 9, 10, 11], [1, 2, 3, 4, 7, 9, 10, 11]), ("vera", [1, 2, 3, 4, 7, 9, 10, 11], []), ("cora", [4, 9, 10], []),
            ("oona", [3], []), ("dario", [3], [3]), ("ines", [], []), ("ada", [], []),
        ];
        foreach (var (contact, seen, managed) in expected)
        {
            var id = environment.Main.Contacts[contact];
            foreach (var (path, cases) in new[] { ("view", seen), ("manage", managed) })
            {
                var rows = await world.ListAsync(id, Rule.Path(path), site: "partners");
                Assert.True(rows!.SetEquals(cases.Select(Case)), $"{contact} by {path}: {Names(rows)}");
                for (var n = 1; n <= 11; n++) Assert.Equal(cases.Contains(n), await world.MayAsync(Privilege.Read, id, Case(n), Rule.Path(path), site: "partners"));
            }

            Assert.Equal(managed.Contains(3), await world.MayAsync(Privilege.Write, id, Case(3), Rule.Path("manage"), site: "partners"));
            Assert.False(await world.MayAsync(Privilege.Write, id, Case(3), Rule.Path("view"), site: "partners"));
        }

        // With the baseline of a mapped user: only the rows that both allow. Cora manages South by a grant, and may see her own case there by a permission.
        try
        {
            await environment.GrantAsync("cora", "suppliers", "Supplier Viewer");
            var cora = environment.Main.Contacts["cora"];
            await environment.MapUserAsync("cora", "suppliers", website: true);
            Assert.Equal([Case(4), Case(9), Case(10)], (await world.ListAsync(cora, site: "suppliers"))!);
            using var setup = environment.Client();
            using var ended = await setup.PatchAsJsonAsync($"smp_cases({Case(9)})", new Dictionary<string, object> { ["smp_AccountId@odata.bind"] = $"/accounts({Account(5)})" }, AccessWorld.Token);
            ended.EnsureSuccessStatusCode();
            Assert.Equal([Case(4), Case(10)], (await world.ListAsync(cora, Rule.All(Rule.Baseline(), Rule.Path("view")), site: "suppliers"))!);
            // Either of both rules: one query of the application user gives the rows of the one and of the other, and no more.
            var either = (await world.ListAsync(cora, site: "suppliers"))!;
            either.UnionWith((await world.ListAsync(cora, Rule.Path("view"), site: "suppliers"))!);
            Assert.Equal(either.Order(), (await world.ListAsync(cora, Rule.Any(Rule.Baseline(), Rule.Path("view")), site: "suppliers"))!.Order());
            // Liam has the row of the permission below and no grant, so he gets nothing.
            await environment.GrantAsync("liam", "suppliers", "Supplier Viewer");
            await environment.MapUserAsync("liam", "suppliers", website: true);
            var liam = environment.Main.Contacts["liam"];
            Assert.Equal([Case(5), Case(6), Case(9)], (await world.ListAsync(liam, site: "suppliers"))!);
            Assert.Empty((await world.ListAsync(liam, Rule.All(Rule.Baseline(), Rule.Path("view")), site: "suppliers"))!);
            Assert.Equal([Case(5), Case(6), Case(9)], (await world.ListAsync(liam, Rule.Any(Rule.Baseline(), Rule.Path("view")), site: "suppliers"))!);
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    // ------------------------------------------------------------------------------------------------ writes

    /// <summary>The same changes through a portal and through Portaqor, one after the other on the same rows.</summary>
    [Fact]
    public async Task Portaqor_never_writes_what_the_portal_refuses()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        var wrong = new List<string>();
        var (both, neither) = (0, 0);
        void Compare(string what, bool theirs, PortaqorException? refusal)
        {
            if (refusal is not null && refusal.Code is not ErrorCode.Denied) wrong.Add($"{what}: {refusal}");
            if (theirs != refusal is null) wrong.Add($"{what}: portal {theirs}, Portaqor {refusal?.Message ?? "allows"}");
            else if (theirs) both++;
            else neither++;
        }

        try
        {
            var update = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_postcode"]);
            foreach (var (contact, portal) in new[] { ("ada", "customers"), ("bram", "customers"), ("cleo", "customers"), ("dario", "customers"), ("greta", "customers"), ("hugo", "customers"), ("dario", "partners"), ("jonas", "suppliers"), ("kaia", "suppliers") })
            {
                for (var n = 1; n <= 11; n++)
                {
                    using var response = await SendAsync(environment, contact, portal, HttpMethod.Patch, $"smp_cases({Case(n)})", new { smp_postcode = "90000" });
                    Compare($"{contact} on {portal} changes case {n}", response.IsSuccessStatusCode, await world.UpdateAsync(update, environment.Main.Contacts[contact], Case(n), new { smp_postcode = "90001" }, portal));
                }
            }

            // Moving a case to another account or contact needs the right to link there, before and after.
            foreach (var (contact, portal, n, account) in new[] { ("ada", "customers", 1, 4), ("ada", "customers", 1, 2), ("cleo", "customers", 4, 2), ("jonas", "suppliers", 9, 5) })
            {
                using var response = await SendAsync(environment, contact, portal, HttpMethod.Patch, $"smp_cases({Case(n)})", new Dictionary<string, object> { ["smp_AccountId@odata.bind"] = $"/accounts({Account(account)})" });
                Compare($"{contact} on {portal} moves case {n} to account {account}", response.IsSuccessStatusCode, await world.UpdateAsync(
                    Ask.Rules(Rule.Baseline(), Privilege.Write, lookups: [Ask.Link("smp_accountid", "account", Rule.Baseline())], changesAccess: ["smp_accountid"]), environment.Main.Contacts[contact], Case(n), new { smp_accountid = Account(account) }, portal));
            }

            var create = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Rule.Baseline()), Ask.Link("smp_contactid", "contact", Rule.Baseline())], changesAccess: ["smp_accountid", "smp_contactid"]);
            foreach (var (contact, portal, owner, account) in new (string, string, string?, int?)[]
            {
                ("cleo", "customers", "cleo", null), ("cleo", "customers", "cleo", 4), ("cleo", "customers", "ada", null), ("ada", "customers", null, 2), ("ada", "customers", null, 4),
                ("bram", "customers", "bram", null), ("bram", "customers", "bram", 2), ("jonas", "suppliers", "jonas", null), ("kaia", "suppliers", "kaia", null), ("dario", "partners", "ada", null),
            })
            {
                var values = new Dictionary<string, object> { ["smp_title"] = "new" };
                if (owner is not null) values["smp_ContactId@odata.bind"] = $"/contacts({environment.Main.Contacts[owner]})";
                if (account is { } number) values["smp_AccountId@odata.bind"] = $"/accounts({Account(number)})";
                using var response = await SendAsync(environment, contact, portal, HttpMethod.Post, "smp_cases", values);
                var (_, refusal) = await world.CreateAsync(create, environment.Main.Contacts[contact], new Dictionary<string, object?>
                {
                    ["smp_title"] = "new", ["smp_contactid"] = owner is null ? null : environment.Main.Contacts[owner], ["smp_accountid"] = account is { } id ? Account(id) : null,
                }.Where(value => value.Value is not null).ToDictionary(), portal);
                Compare($"{contact} on {portal} creates a case of {owner} for account {account}", response.IsSuccessStatusCode, refusal);
            }

            // Without a contact Portaqor fills its own caller in, and the row says so.
            var (made, denied) = await world.CreateAsync(Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"]), environment.Main.Contacts["cleo"], new { smp_title = "mine" }, "customers");
            Assert.Null(denied);
            Assert.Equal(environment.Main.Contacts["cleo"], (Guid?)(await RowAsync(environment, $"smp_cases({made})"))["_smp_contactid_value"]);

            var delete = Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true);
            foreach (var (contact, portal, first, second) in new[] { ("bram", "customers", 2, 2), ("cleo", "customers", 4, 4), ("ada", "customers", 4, 4), ("ada", "customers", 2, 7), ("greta", "customers", 5, 6), ("kaia", "suppliers", 10, 10) })
            {
                using var response = await SendAsync(environment, contact, portal, HttpMethod.Delete, $"smp_cases({Case(first)})");
                Compare($"{contact} on {portal} deletes case {second}", response.IsSuccessStatusCode, await world.DeleteAsync(delete, environment.Main.Contacts[contact], Case(second), portal));
            }
        }
        finally
        {
            await environment.ResetAsync();
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
        Assert.True(both >= 15 && neither >= 60, $"{both} allowed, {neither} refused");
    }

    /// <summary>A link needs Append on one row and Append To on the other, for a lookup and for a many-to-many relationship.</summary>
    [Fact]
    public async Task A_link_needs_the_pair_of_rights_as_on_the_portal()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        Guid cleo = environment.Main.Contacts["cleo"], tag = new("7a600000-0000-4000-8000-000000000002");
        var comment = Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_comment", TargetKind.Create, writes: ["smp_name"], lookups: [Ask.Link("smp_caseid", "smp_case", Rule.Baseline())], changesAccess: ["smp_caseid"]);
        var link = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_smp_tag", "smp_tag", Rule.Baseline())]);
        var answers = new List<string>();
        try
        {
            // A comment on the own case, and a tag on another one: Append To on the row that changes, which is the comment or the case, and Append on
            // the case or tag at the other end. The simulator needs a moment for every change of a permission.
            await CompareAsync(true, true, ("Comments on own cases", """{"appendto":true}"""));
            await CompareAsync(true, false, ("Comments on own cases", """{"appendto":false}"""), ("Own cases", """{"appendto":false}"""));
            await CompareAsync(false, false, ("Own cases", """{"append":false,"appendto":false}"""), ("Tags", """{"append":false}"""));
            await CompareAsync(false, true, ("Comments on own cases", """{"appendto":true}"""), ("Own cases", """{"append":false,"appendto":true}"""));
        }
        finally
        {
            await environment.ResetAsync();
        }

        Assert.All(answers, answer => Assert.EndsWith(answer.Contains("append True, append to True", StringComparison.Ordinal) ? "portal True, Portaqor True" : "portal False, Portaqor False", answer, StringComparison.Ordinal));
        Assert.Equal(8, answers.Count);

        async Task CompareAsync(bool append, bool appendTo, params (string Permission, string Change)[] changes)
        {
            foreach (var (permission, change) in changes) await environment.SetPermissionAsync("customers", permission, change);
            world.Get<AccessFacts>().ClearAll();
            using var commented = await SendAsync(environment, "cleo", "customers", HttpMethod.Post, "smp_comments", new Dictionary<string, object> { ["smp_name"] = "x", ["smp_CaseId@odata.bind"] = $"/smp_cases({Case(4)})" });
            var (_, refusal) = await world.CreateAsync(comment, cleo, new { smp_name = "x", smp_caseid = Case(4) }, "customers");
            answers.Add($"comment, append {append}, append to {appendTo}: portal {commented.IsSuccessStatusCode}, Portaqor {refusal is null}");
            if (refusal is not null) Assert.DoesNotContain("ChangesAccess", refusal.Message, StringComparison.Ordinal);
            using var tagged = await SendAsync(
                environment, "cleo", "customers", HttpMethod.Post, $"smp_cases({Case(8)})/smp_case_smp_tag/$ref", new Dictionary<string, object> { ["@odata.id"] = new Uri(environment.Portal("customers").Origin, $"/_api/smp_tags({tag})") });
            refusal = await world.LinkAsync(link, cleo, Case(8), "smp_case_smp_tag", tag, site: "customers");
            answers.Add($"tag, append {append}, append to {appendTo}: portal {tagged.IsSuccessStatusCode}, Portaqor {refusal is null}");
        }
    }

    /// <summary>
    /// On "suppliers" Jonas links a tag to his case and removes it, and each right of the table permissions that is taken away ends it: Append To on
    /// the case and Append on the tag. The other two are asked of the generated filters, by Dataverse where the site acts as the user, which the
    /// simulated one does not do for them (see the fake), and by Portaqor otherwise.
    /// </summary>
    [Fact]
    public async Task A_many_to_many_link_of_a_mapped_user_is_made_and_removed()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        Guid jonas = environment.Main.Contacts["jonas"], tag = new("7a600000-0000-4000-8000-000000000002");
        var link = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_smp_tag", "smp_tag", Rule.Baseline())]);
        try
        {
            await environment.MapUserAsync("jonas", "suppliers", website: true);
            await ExpectAsync(Case(9), allowed: true);
            // A row of somebody else.
            await ExpectAsync(Case(10), allowed: false);
            foreach (var (permission, right) in new[] { ("Edit own cases", "appendto"), ("Tags", "append") })
            {
                await environment.SetPermissionAsync("suppliers", permission, $$"""{"{{right}}":false}""");
                await ExpectAsync(Case(9), allowed: false, $"{permission} without {right}");
                await environment.SetPermissionAsync("suppliers", permission, $$"""{"{{right}}":true}""");
            }

            await ExpectAsync(Case(9), allowed: true);
        }
        finally
        {
            await environment.ResetAsync();
        }

        async Task ExpectAsync(Guid row, bool allowed, string what = "all rights")
        {
            foreach (var unlink in new[] { false, true })
            {
                world.Get<AccessFacts>().ClearAll();
                var refusal = await world.LinkAsync(link, jonas, row, "smp_case_smp_tag", tag, unlink, site: "suppliers");
                Assert.True(refusal is null == allowed, $"{what}, {(unlink ? "unlink" : "link")}: {refusal?.Message ?? "allowed"}");
            }
        }
    }

    /// <summary>
    /// A note that a consumer's own operation creates or moves is a child row like any other. With standard authorization the answer is the one of the
    /// portal's own Web API, and with enhanced authorization never more than the portal's own Web API does, whether the record is named with Under or with a lookup.
    /// </summary>
    [Fact]
    public async Task A_note_of_an_operation_is_allowed_as_on_the_portal()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        var under = Ask.Rules(Rule.Baseline(), Privilege.Create, "annotation", TargetKind.Create, writes: ["subject"], under: new UnderRule("objectid", "smp_case", input => ((CaseInput)input).CaseId));
        var lookup = Ask.Rules(Rule.Baseline(), Privilege.Create, "annotation", TargetKind.Create, writes: ["subject"], lookups: [Ask.Link("objectid", "smp_case", Rule.Baseline())], changesAccess: ["objectid"]);
        var move = Ask.Rules(Rule.Baseline(), Privilege.Write, "annotation", lookups: [Ask.Link("objectid", "smp_case", Rule.Baseline())], changesAccess: ["objectid"]);
        var wrong = new List<string>();
        var (allowed, refused) = (0, 0);
        using var setup = environment.Client();
        try
        {
            foreach (var (contact, portal, notes, cases, first, foreign) in new[]
            {
                ("ada", "customers", "Notes on own cases", "Own cases", 1, 4), ("ada", "partners", "Notes on own cases", "Own cases", 1, 4),
                ("jonas", "suppliers", "Notes on edited cases", "Edit own cases", 9, 4),
            })
            {
                var contactId = environment.Main.Contacts[contact];
                foreach (var (what, note, record) in new (string, string?, string?)[]
                {
                    ("every right", """{"create":true,"write":true,"append":true,"appendto":true}""", null),
                    ("as shipped", null, null),
                    ("no Append on the note", """{"append":false,"appendto":true}""", null),
                    ("no Append To on the note", """{"append":true,"appendto":false}""", null),
                    ("no Append on the case", """{"appendto":true}""", """{"append":false}"""),
                    ("no Append To on the case", """{"appendto":true}""", """{"appendto":false}"""),
                    ("Global notes without append rights", """{"scope":756150000,"append":false,"appendto":false}""", null),
                    ("no append right at all", """{"append":false,"appendto":false}""", """{"append":false,"appendto":false}"""),
                })
                {
                    await environment.ResetAsync();
                    if (note is not null) await environment.SetPermissionAsync(portal, notes, note);
                    if (record is not null) await environment.SetPermissionAsync(portal, cases, record);
                    if (portal == "suppliers") await environment.MapUserAsync(contact, portal, website: true);
                    world.Get<AccessFacts>().ClearAll();
                    foreach (var (which, n) in new[] { ("own case", first), ("foreign case", foreign) })
                    {
                        using var posted = await SendAsync(environment, contact, portal, HttpMethod.Post, "annotations", new Dictionary<string, object> { ["subject"] = "x", ["objectid_smp_case@odata.bind"] = $"/smp_cases({Case(n)})" });
                        var (_, byUnder) = await world.CreateAsync(under, contactId, new { subject = "x" }, portal, new CaseInput(Case(n)));
                        var (_, byLookup) = await world.CreateAsync(lookup, contactId, new { subject = "x", objectid = new RowReference("smp_case", Case(n)) }, portal);
                        Compare($"{contact} on {portal}, {what}, note on {which} with Under", posted.IsSuccessStatusCode, byUnder, portal != "suppliers" || (what == "every right" && which == "own case"));
                        Compare($"{contact} on {portal}, {what}, note on {which} with a lookup", posted.IsSuccessStatusCode, byLookup, portal != "suppliers" || (what == "every right" && which == "own case"));
                    }

                    // A note that is there already moves to another case of the contact, and to a foreign one.
                    using var opened = await setup.PostAsJsonAsync("smp_cases", new Dictionary<string, object> { ["smp_title"] = "second", ["smp_ContactId@odata.bind"] = $"/contacts({contactId})" }, AccessWorld.Token);
                    opened.EnsureSuccessStatusCode();
                    var second = Guid.Parse(opened.Headers.GetValues("OData-EntityId").Single().Split('(', ')')[1]);
                    foreach (var (which, target) in new[] { ("own case", second), ("foreign case", Case(foreign)) })
                    {
                        using var made = await setup.PostAsJsonAsync("annotations", new Dictionary<string, object> { ["subject"] = "old", ["objectid_smp_case@odata.bind"] = $"/smp_cases({Case(first)})" }, AccessWorld.Token);
                        made.EnsureSuccessStatusCode();
                        var id = Guid.Parse(made.Headers.GetValues("OData-EntityId").Single().Split('(', ')')[1]);
                        world.Get<AccessFacts>().ClearAll();
                        var refusal = await world.UpdateAsync(move, contactId, id, new { objectid = new RowReference("smp_case", target) }, portal);
                        using var back = await setup.PatchAsJsonAsync($"annotations({id})", new Dictionary<string, object> { ["objectid_smp_case@odata.bind"] = $"/smp_cases({Case(first)})" }, AccessWorld.Token);
                        back.EnsureSuccessStatusCode();
                        using var patched = await SendAsync(environment, contact, portal, HttpMethod.Patch, $"annotations({id})", new Dictionary<string, object> { ["objectid_smp_case@odata.bind"] = $"/smp_cases({target})" });
                        TestContext.Current.TestOutputHelper!.WriteLine("DEBUG " + await patched.Content.ReadAsStringAsync(AccessWorld.Token) + " | " + refusal?.Message);
                        Compare($"{contact} on {portal}, {what}, note moved to {which}", patched.IsSuccessStatusCode, refusal, portal != "suppliers" || (what == "every right" && which == "own case"));
                    }
                }
            }
        }
        finally
        {
            await environment.ResetAsync();
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
        Assert.True(allowed >= 24 && refused >= 40, $"{allowed} allowed, {refused} refused");

        // Never wider than the portal, and where the answers must be equal, not narrower either.
        void Compare(string what, bool theirs, PortaqorException? refusal, bool mustBeEqual)
        {
            if (refusal is not null && refusal.Code is not ErrorCode.Denied) wrong.Add($"{what}: {refusal}");
            if (refusal is null && !theirs) wrong.Add($"{what}: the portal refuses, Portaqor allows");
            if (mustBeEqual && theirs != refusal is null) wrong.Add($"{what}: portal {theirs}, Portaqor {refusal?.Message ?? "allows"}");
            if (refusal is null) allowed++;
            else refused++;
            TestContext.Current.TestOutputHelper!.WriteLine($"{what}: portal {theirs}, Portaqor {refusal is null}");
        }
    }

    /// <summary>Every other test counts on it: a reset leaves a contact with the web roles that it had, on both data models.</summary>
    [Fact]
    public async Task A_reset_takes_back_a_granted_web_role()
    {
        var environment = await mirage.EnvironmentAsync();
        await environment.ResetAsync();
        Guid ada = environment.Main.Contacts["ada"];
        foreach (var (portal, links) in new[] { ("customers", "adx_webrole_contact"), ("partners", "powerpagecomponent_mspp_webrole_contact") })
        {
            async Task<string> RolesAsync() => Names((await RowAsync(environment, $"contacts({ada})/{links}"))["value"]!.AsArray()
                .Select(role => (Guid)(role!["adx_webroleid"] ?? role["powerpagecomponentid"])!));
            var before = await RolesAsync();

            await environment.GrantAsync("ada", portal, "Coordinator");
            var granted = await RolesAsync();
            await environment.ResetAsync();

            Assert.NotEqual(before, granted);
            Assert.Equal(before, await RolesAsync());
        }
    }

    // ------------------------------------------------------------------------------------------------ the mapped user

    /// <summary>The security roles and record filters that the simulated portal generates, as Portaqor reads them.</summary>
    [Fact]
    public async Task The_generated_filters_of_a_mapped_user_count_and_lost_rights_end_them()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = Over(environment);
        Assert.Empty((await world.CheckAsync()).Errors);
        Guid jonas = environment.Main.Contacts["jonas"], bram = environment.Main.Contacts["bram"];
        var update = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_postcode"]);
        Task<bool> ReadsAsync() => world.MayAsync(Privilege.Read, jonas, Case(9), site: "suppliers");
        try
        {
            await environment.MapUserAsync("jonas", "suppliers", website: true);
            Assert.True(await ReadsAsync());
            Assert.Null(await world.UpdateAsync(update, jonas, Case(9), new { smp_postcode = "1" }, "suppliers"));
            Assert.Equal("1", (string?)(await RowAsync(environment, $"smp_cases({Case(9)})"))["smp_postcode"]);
            Assert.Contains("record filter for", string.Join('\n', await world.Access.ExplainAsync(new AccessRequest { Call = world.Call(null, jonas, null, "suppliers"), Rules = update, RecordId = Case(9), MaxAge = TimeSpan.FromMinutes(1) }, AccessWorld.Token)), StringComparison.Ordinal);

            await environment.RevokeAsync("jonas", "suppliers", "Supplier Editor");
            // The simulator takes the security role from the user when the contact visits the portal the next time.
            await environment.MapUserAsync("jonas", "suppliers");
            world.Get<AccessFacts>().ClearAll();
            Assert.False(await ReadsAsync());
            Assert.Equal(ErrorCode.Denied, (await world.UpdateAsync(update, jonas, Case(9), new { smp_postcode = "3" }, "suppliers"))?.Code);

            // An empty website counts while the environment has one such portal. A mapping that is not active does not.
            await environment.GrantAsync("jonas", "suppliers", "Supplier Editor");
            await environment.MapUserAsync("jonas", "suppliers", website: false);
            world.Get<AccessFacts>().ClearAll();
            Assert.True(await ReadsAsync());
            using var setup = environment.Client();
            var mapping = (await RowAsync(environment, $"powerpagesusermappings?$filter=_contact_value eq {jonas}"))["value"]!.AsArray().Single()!;
            using var ended = await setup.PatchAsJsonAsync($"powerpagesusermappings({mapping["powerpagesusermappingid"]})", new { statecode = 1, statuscode = 2 }, AccessWorld.Token);
            ended.EnsureSuccessStatusCode();
            world.Get<AccessFacts>().ClearAll();
            Assert.False(await ReadsAsync());
            Assert.True(await world.MayAsync(Privilege.Read, bram, Case(2), site: "customers"));
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    /// <summary>
    /// A real portal writes its record filters some minutes after a permission changed. Until then the user of the contact still reaches the rows in
    /// Dataverse, and Portaqor, which reads the permissions as well, gives them to nobody.
    /// </summary>
    [Fact]
    public async Task A_permission_that_was_taken_away_counts_while_the_record_filters_lag()
    {
        // Its own environment: the delay would hold back every change of the shared one.
        await using var late = new LaggingMirage();
        var environment = await late.EnvironmentAsync();
        var jonas = environment.Main.Contacts["jonas"];
        var user = await environment.MapUserAsync("jonas", "suppliers", website: true);
        await using var world = AccessWorld.Over(environment);
        Assert.True(await world.MayAsync(Privilege.Read, jonas, Case(9), site: "suppliers"));

        await environment.SetPermissionAsync("suppliers", "Edit own cases", """{"read":false}""");

        using var asJonas = environment.Client("pages");
        asJonas.DefaultRequestHeaders.Add("MSCRMCallerID", user.ToString("D"));
        using var stillThere = await asJonas.GetAsync($"smp_cases({Case(9)})?$select=smp_title", AccessWorld.Token);
        Assert.True(stillThere.IsSuccessStatusCode, $"The record filters do not lag: {stillThere.StatusCode}");

        world.Get<AccessFacts>().ClearAll();
        Assert.False(await world.MayAsync(Privilege.Read, jonas, Case(9), site: "suppliers"));
        Assert.DoesNotContain(Case(9), await world.ListAsync(jonas, site: "suppliers") ?? []);
    }

    private sealed class LaggingMirage : MirageFixture
    {
        protected override string Organizations => "main";

        // Longer than any test, so the change never arrives.
        protected override int RecordFilterDelaySeconds => 86400;
    }

    /// <summary>The settings say another model than the portal has. Only what needs it is refused.</summary>
    [Fact]
    public async Task A_wrong_model_refuses_only_the_baseline_that_needs_it()
    {
        var environment = await mirage.EnvironmentAsync();
        await environment.MapUserAsync("jonas", "suppliers", website: true);
        Guid jonas = environment.Main.Contacts["jonas"], bram = environment.Main.Contacts["bram"];
        await using var world = AccessWorld.Over(environment, settings: new() { ["Portaqor:Sites:suppliers:PermissionModel"] = "Standard", ["Portaqor:Sites:customers:PermissionModel"] = "Enhanced" });
        foreach (var (contact, row, site, reason) in new[] { (jonas, 9, "suppliers", "this portal uses enhanced authorization"), (bram, 2, "customers", "enhanced authorization is off") })
        {
            var decision = await world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read), contact, Case(row), site);
            Assert.False(decision.IsAllowed);
            Assert.Contains(reason, decision.Reason, StringComparison.Ordinal);
            Assert.True(await world.MayAsync(Privilege.Read, contact, Case(row), Rule.SignedIn(), site: site));
        }
    }

    // ------------------------------------------------------------------------------------------------ the minute

    /// <summary>The real clock and the default settings. Nobody tells Portaqor about the changes, and pages go on asking.</summary>
    [Fact]
    public async Task A_lost_role_grant_or_contact_counts_for_a_minute_at_most()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = AccessWorld.Over(
            environment, settings: PathTests.Settings("view", "read", "smp_access via smp_granteecontactid | statecode = 0", "account via smp_scopeaccountid", "smp_case via smp_accountid"));
        await world.RefreshAsync();
        (string Contact, Guid Row, string Site, Rule Rule)[] questions = [("ada", Case(2), "customers", Rule.Baseline()), ("elin", Case(1), "partners", Rule.Path("view")), ("cleo", Case(4), "customers", Rule.Baseline())];
        Task<bool> MayAsync(int i) => world.MayAsync(Privilege.Read, environment.Main.Contacts[questions[i].Contact], questions[i].Row, questions[i].Rule, site: questions[i].Site);
        for (var i = 0; i < 3; i++) Assert.True(await MayAsync(i));
        using var setup = environment.Client();
        try
        {
            await environment.RevokeAsync("ada", "customers", "Case Manager");
            foreach (var address in new[] { "smp_accesses(acce0000-0000-4000-8000-000000000001)", $"contacts({environment.Main.Contacts["cleo"]})" })
            {
                using var ended = await setup.PatchAsJsonAsync(address, new { statecode = 1, statuscode = 2 }, AccessWorld.Token);
                ended.EnsureSuccessStatusCode();
            }

            var watch = Stopwatch.StartNew();
            var refused = new TimeSpan?[3];
            while (refused.Contains(null) && watch.Elapsed < TimeSpan.FromSeconds(75))
            {
                for (var i = 0; i < 3; i++)
                {
                    // The time before the question counts: what is refused was refused then already.
                    var asked = watch.Elapsed;
                    if (refused[i] is null && !await MayAsync(i)) refused[i] = asked;
                }

                await Task.Delay(500, AccessWorld.Token);
            }

            TestContext.Current.TestOutputHelper!.WriteLine(string.Join(", ", refused.Select((time, i) => $"{questions[i].Contact}: {time?.TotalSeconds:0} s")));
            Assert.All(refused, time => Assert.InRange(time ?? TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromSeconds(60)));
        }
        finally
        {
            await environment.ResetAsync();
        }
    }

    // ------------------------------------------------------------------------------------------------ the portal

    private static async Task<JsonNode> RowAsync(MirageEnvironment environment, string address)
    {
        using var client = environment.Client();
        return (await client.GetFromJsonAsync<JsonNode>(address, AccessWorld.Token))!;
    }

    /// <summary>A call of the portal's own Web API, as a page makes it.</summary>
    private async Task<HttpResponseMessage> SendAsync(MirageEnvironment environment, string contact, string portal, HttpMethod method, string address, object? body = null)
    {
        var origin = environment.Portal(portal).Origin;
        if (!_signedIn.TryGetValue((contact, portal), out var session))
        {
            var cookie = await environment.SignInAsync(contact, portal);
            using var asking = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/_layout/tokenhtml")) { Headers = { { "Cookie", cookie } } };
            using var form = await _http.SendAsync(asking, AccessWorld.Token);
            var cookies = form.Headers.TryGetValues("Set-Cookie", out var set) ? set.Select(value => value.Split(';')[0]) : [];
            session = (string.Join("; ", cookies.Prepend(cookie)), TokenValue().Match(await form.Content.ReadAsStringAsync(AccessWorld.Token)).Groups[1].Value);
            _signedIn[(contact, portal)] = session;
        }

        using var request = new HttpRequestMessage(method, new Uri(origin, $"/_api/{address}"));
        request.Headers.Add("Cookie", session.Cookie);
        request.Headers.Add("__RequestVerificationToken", session.Token);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());
        var response = await _http.SendAsync(request, AccessWorld.Token);
        Assert.True(response.IsSuccessStatusCode || (int)response.StatusCode is 403 or 404, $"{contact} on {portal}, {method} {address}: {response.StatusCode} {await response.Content.ReadAsStringAsync(AccessWorld.Token)}");
        return response;
    }

    [GeneratedRegex("value=\"([^\"]+)\"")]
    private static partial Regex TokenValue();
}

/// <summary>The same with "suppliers" acting as the users of its contacts.</summary>
[Collection(MirageGroup.Name)]
public sealed class PortalUserPortalTests(MirageFixture mirage) : PortalTests(mirage)
{
    protected override string? ActAs => "PortalUser";
}
