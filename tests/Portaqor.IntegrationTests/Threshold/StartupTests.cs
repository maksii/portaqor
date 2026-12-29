using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>The check before the first call: links, access columns, deletes and the permissions of each portal.</summary>
public sealed partial class StartupTests
{
    private static readonly Dictionary<string, string?> Company = PathTests.Settings("company", "read", "smp_access via smp_contactid | smp_role = 2", "smp_region via smp_regionid+", "smp_case via smp_regionid");

    private static Task Never<TContext>(TContext context, CaseInput input, CancellationToken cancellationToken) => throw new NotSupportedException();

    private static async Task<None> NeverAsync<TContext>(TContext context, CaseInput input, CancellationToken cancellationToken)
    {
        await Never(context, input, cancellationToken);
        return None.Value;
    }

    private static async Task<IReadOnlyList<string>> ErrorsAsync(Action<PortaqorBuilder> register, Action<AccessWorld>? prepare = null)
    {
        await using var world = await AccessWorld.StartAsync(register, settings: Company, services: services => services.AddSingleton(new Evaluator()));
        prepare?.Invoke(world);
        return (await world.CheckAsync()).Errors;
    }

    [Fact]
    public async Task Every_wrong_link_is_named_and_all_of_them_together()
    {
        var errors = await ErrorsAsync(p =>
        {
            p.Operation<CaseInput, None>("simple").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("smp_accountid").Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("customer").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("smp_customerid").Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("owner").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("ownerid").Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("wrong-target").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Lookup("smp_accountid", "contact").Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("wrong-link").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Links("smp_account_smp_case", "account").Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("wrong-parent").OnCreate("smp_task").Under("smp_contactid", "smp_case", input => input.CaseId).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("wrong-evaluator").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Custom<Evaluator>("smp_missing")).Handle(NeverAsync);
        });
        (string Registration, string Name)[] expected =
        [
            ("simple", "'smp_accountid' is a lookup"), ("customer", "'smp_customerid' is a lookup"), ("owner", "'ownerid' is a lookup"), ("wrong-target", "'smp_accountid' of 'smp_case' is no lookup to 'contact'"),
            ("wrong-link", "'smp_account_smp_case' is no many-to-many relationship"), ("wrong-parent", "'smp_contactid' of 'smp_task' is no lookup to 'smp_case'"), ("wrong-evaluator", "'smp_missing'"),
        ];
        foreach (var (registration, name) in expected) Assert.Contains(errors, error => error.Contains(registration, StringComparison.Ordinal) && error.Contains(name, StringComparison.Ordinal));
    }

    /// <summary>Each one stops the start without <c>ChangesAccess</c>, and starts with it.</summary>
    [Fact]
    public async Task A_write_that_decides_about_access_must_be_declared()
    {
        void Register(PortaqorBuilder p, bool isDeclared)
        {
            string[] Declared(params string[] names) => isDeclared ? names : [];
            // Used by a permission, also one of another site of the environment, by a path with its hierarchy, by an evaluator, and always.
            p.Operation<CaseInput, None>("permission").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Lookup("smp_accountid", "account").ChangesAccess(Declared("smp_accountid")).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("grant").OnCreate("smp_access").Writes("smp_role").ChangesAccess(Declared("smp_role")).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("hierarchy").OnRecord("smp_region", input => input.CaseId, Privilege.Write).Lookup("smp_parentid", "smp_region").ChangesAccess(Declared("smp_parentid")).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("evaluator").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("smp_priority").ChangesAccess(Declared("smp_priority")).Allow(Rule.Custom<Evaluator>("smp_priority")).Handle(NeverAsync);
            p.Operation<CaseInput, None>("mail").OnRecord("contact", input => input.CaseId, Privilege.Write).Writes("emailaddress1", "firstname").ChangesAccess(Declared("emailaddress1")).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("relationship").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Links("smp_case_contact", "contact").ChangesAccess(Declared("smp_case_contact")).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("path").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Path("company")).Handle(NeverAsync);
            p.Operation<CaseInput, None>("harmless").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("smp_title").Allow(Rule.SignedIn()).Handle(NeverAsync);
        }

        async Task<IReadOnlyList<string>> CheckAsync(bool isDeclared)
        {
            await using var world = await AccessWorld.StartAsync(
                p => Register(p, isDeclared), [new PortalPlan("customers"), new PortalPlan("partners", DataModel.Enhanced)], Company, services: services => services.AddSingleton(new Evaluator()));
            var (own, other) = (world.Site, world.Sites["partners"]);
            own.Permission("by contact", "smp_case", Scope.Contact, Rights.Read, [own.AuthenticatedUsers], "smp_case_contact");
            other.Permission("by account", "smp_case", Scope.Account, Rights.Read, [other.AuthenticatedUsers], "smp_account_smp_case");
            return (await world.CheckAsync()).Errors;
        }

        var errors = await CheckAsync(isDeclared: false);
        foreach (var (registration, name, reason) in new[]
        {
            ("permission", "smp_accountid", "'by account' of the site 'partners'"), ("grant", "smp_role", "the access path 'company'"), ("hierarchy", "smp_parentid", "the access path 'company'"), ("evaluator", "smp_priority", "Evaluator"),
            ("mail", "emailaddress1", "the sign-in"), ("relationship", "smp_case_contact", "'by contact' of the site 'customers'"),
        })
        {
            Assert.Contains(errors, error => error.Contains($"operation {registration}", StringComparison.Ordinal) && error.Contains($"'{name}'", StringComparison.Ordinal) && error.Contains(reason, StringComparison.Ordinal));
        }

        Assert.DoesNotContain(errors, error => error.Contains("harmless", StringComparison.Ordinal) || error.Contains("firstname", StringComparison.Ordinal));
        Assert.Empty(await CheckAsync(isDeclared: true));
    }

    private const int Others = 100;

    /// <summary>A portal with permissions on a hundred tables that the service has nothing to do with, and a slow Dataverse.</summary>
    private static async Task<AccessWorld> ManyTablesAsync(Action<PortaqorBuilder> register, TimeSpan? delay = null)
    {
        var world = await AccessWorld.StartAsync(register, prepare: d =>
        {
            for (var i = 0; i < Others; i++) d.Table($"smp_Other{i}", t => t.Lookup("smp_ContactId", "contact", $"smp_contact_smp_other{i}"), name: "smp_Name");
        });
        var site = world.Site;
        var chain = site.Permission("own cases", "smp_case", Scope.Contact, Rights.Read | Rights.Write, [site.AuthenticatedUsers], "smp_contact_smp_case");
        site.Permission("tasks of cases", "smp_task", Scope.Parent, Rights.Read, [site.AuthenticatedUsers], "smp_case_smp_task", chain);
        for (var i = 0; i < Others; i++) site.Permission($"other {i}", $"smp_other{i}", Scope.Contact, Rights.Read, [site.AuthenticatedUsers], $"smp_contact_smp_other{i}");
        if (delay is { } time) world.Dataverse.Faults.Add(Fault.Delay(time), request => request.Table is "$batch" or "EntityDefinitions");
        return world;
    }

    private static HashSet<string> TablesAsked(AccessWorld world) =>
        [.. world.Dataverse.Requests.Operations.Select(request => TablePattern().Match(request.DecodedAddress)).Where(match => match.Success).Select(match => match.Groups[1].Value)];

    [Fact]
    public async Task A_service_that_only_reads_asks_for_no_table_that_does_not_lead_to_its_own()
    {
        await using var world = await ManyTablesAsync(p => p.Operation<CaseInput, None>("task.read").OnRecord("smp_task", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).ReadOnly().Handle(NeverAsync));

        Assert.Empty((await world.CheckAsync()).Errors);

        var asked = TablesAsked(world);
        Assert.Superset(new HashSet<string> { "smp_task", "smp_case", "contact" }, asked);
        Assert.DoesNotContain(asked, table => table.StartsWith("smp_other", StringComparison.Ordinal));
        // The chain is there for the first call.
        var before = world.Dataverse.Requests.Operations.Count(request => request.Address.StartsWith("EntityDefinitions", StringComparison.Ordinal));
        await world.DecideAsync("task.read", world.Contact(), new CaseInput(Guid.CreateVersion7()));
        Assert.Equal(before, world.Dataverse.Requests.Operations.Count(request => request.Address.StartsWith("EntityDefinitions", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task One_write_with_permissions_on_a_hundred_tables_is_checked_in_time_and_still_guards_the_chains()
    {
        await using var world = await ManyTablesAsync(p =>
        {
            p.Operation<CaseInput, None>("harmless").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Writes("smp_title").Allow(Rule.Baseline()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("move").OnRecord("smp_task", input => input.CaseId, Privilege.Write).Lookup("smp_caseid", "smp_case").Allow(Rule.Baseline()).Handle(NeverAsync);
        }, TimeSpan.FromMilliseconds(300));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var errors = (await world.CheckAsync()).Errors;

        // The number of requests does not depend on how busy the computer is. One for each table would be more than a hundred.
        Assert.InRange(world.Dataverse.Requests.All.Count, 1, 30);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), $"The check took {watch.Elapsed}.");
        Assert.Contains(world.Dataverse.Requests.All, request => InBatch(request, "contact", "powerpagesite", "adx_website"));
        Assert.Contains(world.Dataverse.Requests.All, request => InBatch(request, "adx_webrole", "adx_entitypermission", "adx_entitypermission_webrole"));
        Assert.Contains("operation move", Assert.Single(errors), StringComparison.Ordinal);
        Assert.Contains("'smp_caseid'", errors[0], StringComparison.Ordinal);
        Assert.Equal(Others, TablesAsked(world).Count(table => table.StartsWith("smp_other", StringComparison.Ordinal)));
    }

    private static bool InBatch(DataverseRequest request, params string[] tables) =>
        tables.All(table => request.Parts.Any(part => TablePattern().Match(part.DecodedAddress).Groups[1].Value == table));

    /// <summary>A gateway in front of Dataverse can refuse a large batch, and one table can fail alone. Neither may hide the others.</summary>
    [Fact]
    public async Task Tables_that_a_batch_does_not_answer_are_asked_alone()
    {
        await using var world = await ManyTablesAsync(p => p.Operation<CaseInput, None>("move").OnRecord("smp_task", input => input.CaseId, Privilege.Write).Lookup("smp_caseid", "smp_case").Allow(Rule.Baseline()).Handle(NeverAsync));
        world.Dataverse.Faults.Add(Fault.Error(413, "0x0", "Too large."), request => request.Table == "$batch" && request.Body.Split("EntityDefinitions(").Length > 4);

        Assert.Contains("'smp_caseid'", Assert.Single((await world.CheckAsync()).Errors), StringComparison.Ordinal);
        Assert.Equal(Others, TablesAsked(world).Count(table => table.StartsWith("smp_other", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("500 Internal Server Error")]
    [InlineData("429 Too Many Requests")]
    public async Task A_table_that_fails_inside_a_batch_is_asked_again_alone(string status)
    {
        await using var world = await ManyTablesAsync(p => p.Operation<CaseInput, None>("move").OnRecord("smp_task", input => input.CaseId, Privilege.Write).Lookup("smp_caseid", "smp_case").Allow(Rule.Baseline()).Handle(NeverAsync));
        var failed = 0;
        world.Dataverse.Faults.Add(Fault.ChangedBody(text =>
        {
            const string Fine = "HTTP/1.1 200 OK";
            var at = text.IndexOf(Fine, StringComparison.Ordinal);
            if (at < 0) return text;
            failed++;
            return $"{text[..at]}HTTP/1.1 {status}{text[(at + Fine.Length)..]}";
        }), request => request.Table == "$batch" && request.Body.Split("EntityDefinitions(").Length > 4);

        Assert.Contains("'smp_caseid'", Assert.Single((await world.CheckAsync()).Errors), StringComparison.Ordinal);
        Assert.True(failed > 0);
    }

    /// <summary>A round that does not end in time starts again, so with sites one after the other a slow environment might never open.</summary>
    [Fact]
    public async Task The_sites_of_an_environment_are_checked_side_by_side()
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).ReadOnly().Handle(NeverAsync),
            [.. Enumerable.Range(0, 10).Select(i => new PortalPlan($"site{i}"))]);
        world.Dataverse.Faults.Add(Fault.Delay(TimeSpan.FromMilliseconds(300)), request => request.Table == "$batch");
        Assert.Empty((await world.CheckAsync()).Errors);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty((await world.CheckAsync()).Errors);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"The second check took {watch.Elapsed}.");
    }

    [Fact]
    public async Task A_delete_that_takes_other_rows_with_it_stops_the_start()
    {
        var errors = await ErrorsAsync(p =>
        {
            p.Operation<CaseInput, None>("task").OnRecord("smp_task", input => input.CaseId, Privilege.Delete).Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("declared").OnRecord("smp_task", input => input.CaseId, Privilege.Delete).DeletesChildRows().Allow(Rule.SignedIn()).Handle(NeverAsync);
            p.Operation<CaseInput, None>("step").OnRecord("smp_step", input => input.CaseId, Privilege.Delete).Allow(Rule.SignedIn()).Handle(NeverAsync);
            // Its notes are content that somebody can miss.
            p.Operation<CaseInput, None>("case").OnRecord("smp_case", input => input.CaseId, Privilege.Delete).Allow(Rule.SignedIn()).Handle(NeverAsync);
        });
        Assert.Contains(errors, error => error.Contains("operation task", StringComparison.Ordinal) && error.Contains("smp_step", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("operation case", StringComparison.Ordinal) && error.Contains("annotation", StringComparison.Ordinal));
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public async Task A_stamp_that_decides_about_access_stops_the_start()
    {
        var errors = await ErrorsAsync(
            p => p.StampOriginator("smp_task", onCreate: "smp_contactid").StampOriginator("smp_case", onCreate: "smp_createdfor").StampOriginator("smp_region", onCreate: "smp_parentid"),
            world => world.Site.Permission("own", "smp_task", Scope.Contact, Rights.Read, [world.Site.AuthenticatedUsers], "smp_contact_smp_task"));
        Assert.Contains(errors, error => error.Contains("StampOriginator(smp_task)", StringComparison.Ordinal) && error.Contains("decides about access", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("StampOriginator(smp_region)", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.Contains("smp_createdfor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_website_that_does_not_exist_stops_the_start()
    {
        await using var world = await AccessWorld.StartAsync(settings: new() { ["Portaqor:Sites:customers:WebsiteId"] = Guid.CreateVersion7().ToString("D") });
        Assert.Contains((await world.CheckAsync()).Errors, error => error.Contains("customers", StringComparison.Ordinal) && error.Contains("WebsiteId", StringComparison.Ordinal));
    }

    /// <summary>What an administrator of the portal has to repair is a notice: the service starts, and only the rules that need it refuse.</summary>
    [Fact]
    public async Task Broken_permissions_and_missing_roles_are_notices_and_not_errors()
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Roles("Agent", "Mangaer")).Handle(NeverAsync), [new PortalPlan("customers", DataModel.Enhanced)]);
        var site = world.Site;
        var role = site.Role("Agent");
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        site.Permission("circle 1", "smp_case", Scope.Parent, Rights.Read, [role], "smp_case_parent", second, id: first);
        site.Permission("circle 2", "smp_case", Scope.Parent, Rights.Read, [role], "smp_case_parent", first, id: second);
        site.Permission("custom", "smp_case", Scope.Custom, Rights.Read, [role], fetchXml: "<fetch><entity name=\"smp_case\"/></fetch>");
        site.PermissionWithContent("broken", "{");
        // No registration asks about regions, so nobody has to repair this one.
        site.Permission("elsewhere", "smp_region", Scope.Custom, Rights.Read, [role], fetchXml: "<fetch><entity name=\"smp_region\"/></fetch>");
        Assert.Empty((await world.CheckAsync()).Errors);
        var notices = world.Get<Notices>().Current;
        Assert.DoesNotContain(notices, notice => notice.Text.Contains("'elsewhere'", StringComparison.Ordinal));
        Assert.Contains("'elsewhere'", Assert.Single(world.Get<Notices>().Unused).Text, StringComparison.Ordinal);
        foreach (var text in new[] { "'circle 1'", "'circle 2'", "form a circle", "'custom'", "'broken'" }) Assert.Contains(notices, notice => notice.Source == "permissions/customers" && notice.Text.Contains(text, StringComparison.Ordinal));
        Assert.Contains(notices, notice => notice.Source == "roles/customers" && notice.Text.Contains("'Mangaer'", StringComparison.Ordinal));
        Assert.DoesNotContain(notices, notice => notice.Source == "roles/customers" && notice.Text.Contains("'Agent'", StringComparison.Ordinal));
    }

    /// <summary>
    /// An environment that does not accept a join below a join inside "or" answers the probe with an error. Then the levels are read one after the other, with the
    /// same result.
    /// </summary>
    [Fact]
    public async Task Without_nested_joins_the_levels_are_read_first()
    {
        await using var world = await AccessWorld.StartAsync();
        var d = world.Dataverse;
        var site = world.Site;
        var role = site.Role("Agent");
        var north = d.Add("account", new { name = "North" });
        var ada = world.Contact(north, null, role);
        var top = site.Permission("top", "account", Scope.Contact, Rights.Read, [role], "account_primary_contact");
        var middle = site.Permission("middle", "smp_case", Scope.Parent, Rights.Read, [], "smp_account_smp_case", top);
        site.Permission("bottom", "smp_task", Scope.Parent, Rights.Read, [], "smp_case_smp_task", middle);
        d.Update("account", north, new { primarycontactid = ada });
        var own = d.Add("smp_task", new { smp_name = "own", smp_caseid = d.Add("smp_case", new { smp_title = "own", smp_accountid = north }) });
        d.Add("smp_task", new { smp_name = "foreign", smp_caseid = d.Add("smp_case", new { smp_title = "foreign" }) });
        Assert.Equal([own], (await world.ListAsync(ada, table: "smp_task"))!);

        d.Faults.Add(Fault.Error(400, "0x8004430d", "nested link"), request => request.DecodedAddress.Split("<link-entity").Length > 2);
        await Assert.ThrowsAsync<PortaqorException>(() => world.ListAsync(ada, table: "smp_task"));
        Assert.Empty((await world.CheckAsync()).Errors);
        Assert.Equal([own], (await world.ListAsync(ada, table: "smp_task"))!);
        Assert.True(await world.MayAsync(Privilege.Read, ada, own, table: "smp_task"));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"EntityDefinitions\(LogicalName='([^']+)'\)")]
    private static partial System.Text.RegularExpressions.Regex TablePattern();
}
