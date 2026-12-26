using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Access paths of the consumer: grants with dates, levels, hierarchies and their limits.</summary>
public sealed class PathTests
{
    private static readonly Rule Regions = Rule.Path("regions");

    /// <summary>The settings of a path. A step is <c>table via column</c>, then conditions, and <c>+</c> for the rows below.</summary>
    internal static Dictionary<string, string?> Settings(string name, string allows, params string[] steps)
    {
        var settings = new Dictionary<string, string?>();
        var path = $"Portaqor:AccessPaths:{name}";
        for (var i = 0; i < steps.Length; i++)
        {
            var parts = steps[i].Split(" | ");
            var link = parts[0].Split(" via ");
            settings[$"{path}:Steps:{i}:To"] = settings[$"{path}:Target"] = link[0];
            settings[$"{path}:Steps:{i}:Via"] = link[1].TrimEnd('+');
            if (link[1].EndsWith('+')) settings[$"{path}:Steps:{i}:IncludeDescendants"] = "true";
            for (var k = 1; k < parts.Length; k++) settings[$"{path}:Steps:{i}:Where:{k - 1}"] = parts[k];
        }

        var privileges = allows.Split(' ');
        for (var i = 0; i < privileges.Length; i++) settings[$"{path}:Allows:{i}"] = privileges[i];
        return settings;
    }

    private static readonly string[] Dated =
    [
        "smp_access via smp_contactid | statecode = 0 | smp_validfrom is null or smp_validfrom <= now | smp_validuntil is null or smp_validuntil > now",
        "smp_case via smp_regionid",
    ];

    /// <summary>Every combination of dates and state at the moment of the check, for one row and as a list.</summary>
    [Fact]
    public async Task Grants_count_from_their_start_to_their_end()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        // The account of the grant and the case, both by lookup.
        await using var world = await AccessWorld.StartAsync(settings: Settings("accounts", "read write", Dated[0], "account via smp_accountid", "smp_case via smp_accountid"), time: time);
        var d = world.Dataverse;
        var now = time.GetUtcNow().UtcDateTime;
        var ada = world.Contact();
        var ben = world.Contact();
        (string Name, DateTime? From, DateTime? Until, int State, bool Works)[] grants =
        [
            ("open", null, null, 0, true), ("running", now.AddDays(-1), now.AddDays(1), 0, true), ("started now", now, null, 0, true),
            ("not yet", now.AddSeconds(1), null, 0, false), ("over", null, now.AddSeconds(-1), 0, false), ("ends now", null, now, 0, false), ("inactive", null, null, 1, false),
        ];
        var expected = new HashSet<Guid>();
        foreach (var grant in grants)
        {
            var account = d.Add("account", new { name = grant.Name });
            d.Add("smp_access", new { smp_name = grant.Name, smp_contactid = ada, smp_accountid = account, smp_validfrom = grant.From, smp_validuntil = grant.Until, statecode = grant.State, statuscode = grant.State + 1 });
            var row = d.Add("smp_case", new { smp_title = grant.Name, smp_accountid = account });
            if (grant.Works) expected.Add(row);
            Assert.Equal(grant.Works, await world.MayAsync(Privilege.Read, ada, row, Rule.Path("accounts")));
            Assert.False(await world.MayAsync(Privilege.Read, ben, row, Rule.Path("accounts")));
            world.Get<AccessFacts>().ClearAll();
        }

        d.Add("smp_case", new { smp_title = "of no account" });
        d.Add("smp_access", new { smp_name = "of no account", smp_contactid = ada });
        Assert.Equal(expected, await world.ListAsync(ada, Rule.Path("accounts")));
        Assert.Empty((await world.ListAsync(ben, Rule.Path("accounts")))!);
    }

    /// <summary>A grant that ends in ten seconds must not live for a minute because it was read in time.</summary>
    [Fact]
    public async Task A_cached_grant_ends_and_starts_at_its_own_time()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var world = await AccessWorld.StartAsync(settings: Settings("accounts", "read", Dated[0], "account via smp_accountid", "smp_case via smp_accountid"), time: time);
        var d = world.Dataverse;
        var ada = world.Contact();
        Guid first = d.Add("account", new { name = "first" }), second = d.Add("account", new { name = "second" });
        Guid ending = d.Add("smp_case", new { smp_title = "ending", smp_accountid = first }), starting = d.Add("smp_case", new { smp_title = "starting", smp_accountid = second });
        d.Add("smp_access", new { smp_contactid = ada, smp_accountid = first, smp_validuntil = time.GetUtcNow().UtcDateTime.AddSeconds(10) });
        d.Add("smp_access", new { smp_contactid = ada, smp_accountid = second, smp_validfrom = time.GetUtcNow().UtcDateTime.AddSeconds(20) });
        async Task<(bool, bool)> MayAsync() => (await world.MayAsync(Privilege.Read, ada, ending, Rule.Path("accounts")), await world.MayAsync(Privilege.Read, ada, starting, Rule.Path("accounts")));

        Assert.Equal((true, false), await MayAsync());
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal((true, false), await MayAsync());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((false, false), await MayAsync());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal((false, true), await MayAsync());
    }

    [Theory]
    [InlineData("read", Privilege.Read)]
    [InlineData("create", Privilege.Create)]
    [InlineData("write", Privilege.Write)]
    [InlineData("delete", Privilege.Delete)]
    [InlineData("append", Privilege.Append)]
    [InlineData("appendTo", Privilege.AppendTo)]
    public async Task Allows_grants_only_the_privileges_it_names(string allows, Privilege given)
    {
        await using var world = await AccessWorld.StartAsync(settings: Settings("own", allows, "smp_case via smp_contactid"));
        var ada = world.Contact();
        var mine = world.Dataverse.Add("smp_case", new { smp_title = "mine", smp_contactid = ada });
        foreach (var asked in new[] { Privilege.Read, Privilege.Create, Privilege.Write, Privilege.Delete, Privilege.Append, Privilege.AppendTo })
            Assert.Equal(asked == given, await world.MayAsync(asked, ada, mine, Rule.Path("own")));
    }

    /// <summary>
    /// A viewer of the whole country is a manager of one town. The two must not mix: he manages only below the town. The levels below a
    /// grant count, the ones above and beside it do not.
    /// </summary>
    [Fact]
    public async Task A_hierarchy_keeps_each_role_with_its_scope()
    {
        var settings = Settings("view", "read", "smp_access via smp_contactid | smp_role in [1, 2]", "smp_region via smp_regionid+", "smp_case via smp_regionid");
        foreach (var (key, value) in Settings("manage", "read write", "smp_access via smp_contactid | smp_role = 2", "smp_region via smp_regionid+", "smp_case via smp_regionid")) settings[key] = value;
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers"), new PortalPlan("partners", DataModel.Enhanced)], settings: settings);
        var d = world.Dataverse;
        Guid Region(string name, Guid? parent) => d.Add("smp_region", new { smp_name = name, smp_parentid = parent });
        Guid Case(Guid region) => d.Add("smp_case", new { smp_title = "case", smp_regionid = region });
        var country = Region("country", null);
        var state = Region("state", country);
        var town = Region("town", state);
        var street = Region("street", town);
        var house = Region("house", street);
        var otherTown = Region("other town", state);
        var abroad = Region("abroad", null);
        var cases = new[] { country, state, town, street, house, otherTown, abroad }.ToDictionary(region => region, Case);
        var (ada, ben) = (world.Contact(), world.Contact());
        d.Add("smp_access", new { smp_contactid = ada, smp_regionid = state, smp_role = 1 });
        d.Add("smp_access", new { smp_contactid = ada, smp_regionid = town, smp_role = 2 });
        d.Add("smp_access", new { smp_contactid = ben, smp_regionid = abroad, smp_role = 2 });

        Guid[] seen = [state, town, street, house, otherTown], managed = [town, street, house];
        // Both portals use the same path, and it does not depend on their table permissions.
        foreach (var site in world.Sites.Keys)
        {
            Assert.Equal([.. seen.Select(region => cases[region])], (await world.ListAsync(ada, Rule.Path("view"), site: site))!);
            Assert.Equal([.. managed.Select(region => cases[region])], (await world.ListAsync(ada, Rule.Path("manage"), site: site))!);
            Assert.Equal([cases[abroad]], (await world.ListAsync(ben, Rule.Path("view"), site: site))!);
            foreach (var (region, row) in cases)
            {
                Assert.Equal(seen.Contains(region), await world.MayAsync(Privilege.Read, ada, row, Rule.Path("view"), site: site));
                Assert.Equal(managed.Contains(region), await world.MayAsync(Privilege.Write, ada, row, Rule.Path("manage"), site: site));
                Assert.Equal(region == abroad, await world.MayAsync(Privilege.Write, ben, row, Rule.Path("manage"), site: site));
                Assert.False(await world.MayAsync(Privilege.Write, ada, row, Rule.Path("view"), site: site));
            }
        }
    }

    [Fact]
    public async Task A_path_can_go_over_many_to_many_relationships_and_lookups_in_both_directions()
    {
        // From the cases that name the contact to their tags, and to all cases with one of these tags.
        await using var world = await AccessWorld.StartAsync(settings: Settings("tagged", "read", "smp_case via smp_case_contact", "smp_tag via smp_case_tag", "smp_case via smp_case_tag"));
        var d = world.Dataverse;
        var ada = world.Contact();
        Guid first = d.Add("smp_case", new { smp_title = "first" }), same = d.Add("smp_case", new { smp_title = "same tag" }), other = d.Add("smp_case", new { smp_title = "other tag" });
        Guid pump = d.Add("smp_tag", new { smp_name = "pump" }), pipe = d.Add("smp_tag", new { smp_name = "pipe" });
        d.Link("smp_case_contact", first, ada);
        d.Link("smp_case_tag", first, pump);
        d.Link("smp_case_tag", same, pump);
        d.Link("smp_case_tag", other, pipe);

        Assert.Equal([first, same], (await world.ListAsync(ada, Rule.Path("tagged")))!);
        Assert.False(await world.MayAsync(Privilege.Read, ada, other, Rule.Path("tagged")));
        Assert.Empty((await world.ListAsync(world.Contact(), Rule.Path("tagged")))!);
    }

    /// <summary>2,000 allowed regions: the IDs of a hierarchy do not fit into one query. The list is refused and never shortened.</summary>
    [Fact]
    public async Task Too_many_allowed_rows_refuse_a_list_and_never_shorten_it()
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.AllowAll());
        await using var world = await AccessWorld.StartAsync(settings: Settings("regions", "read", "smp_access via smp_contactid", "smp_region via smp_regionid+", "smp_case via smp_regionid"),
            services: services => services.AddSingleton(evaluator));
        var d = world.Dataverse;
        var (ada, ben) = (world.Contact(), world.Contact());
        var role = world.Site.Role("Agent");
        world.Site.Assign(ada, role);
        world.Site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
        var last = Guid.Empty;
        for (var i = 0; i < 2000; i++)
        {
            last = d.Add("smp_region", new { smp_name = $"region {i}" });
            d.Add("smp_access", new { smp_contactid = ada, smp_regionid = last });
            if (i < 900) d.Add("smp_access", new { smp_contactid = ben, smp_regionid = last });
            if (i % 100 == 0) d.Add("smp_case", new { smp_title = $"case {i}", smp_regionid = last });
        }

        var row = d.Add("smp_case", new { smp_title = "last", smp_regionid = last, smp_contactid = ada });
        var refused = await world.DecideAsync(Ask.Rules(Regions, Privilege.Read, target: TargetKind.List), ada);
        Assert.False(refused.IsAllowed);
        Assert.Contains("900", refused.Reason, StringComparison.Ordinal);
        // Next to another rule the list would only look complete.
        Assert.Null(await world.ListAsync(ada, Rule.Any(Regions, Rule.Baseline())));
        Assert.True(await world.MayAsync(Privilege.Read, ada, row, Rule.Any(Regions, Rule.Baseline())));
        var advised = Rule.Advised<Evaluator>(Regions);
        Assert.Null(await world.ListAsync(ada, Rule.Any(advised, Rule.Baseline())));
        Assert.True(await world.MayAsync(Privilege.Read, ada, row, Rule.Any(advised, Rule.Baseline())));
        Assert.Equal(21, (await world.ListAsync(ada, Rule.Any(advised, Rule.SignedIn())))!.Count);
        // Fewer fit, and then all of them are there.
        Assert.Equal(9, (await world.ListAsync(ben, Regions))!.Count);

        // Few enough grants, and too many regions only together with those below them, which are read in several parts.
        var cleo = world.Contact();
        for (var i = 0; i < 600; i++)
        {
            var above = d.Add("smp_region", new { smp_name = $"above {i}" });
            d.Add("smp_region", new { smp_name = $"below {i}", smp_parentid = above });
            d.Add("smp_access", new { smp_contactid = cleo, smp_regionid = above });
        }

        refused = await world.DecideAsync(Ask.Rules(Regions, Privilege.Read, target: TargetKind.List), cleo);
        Assert.False(refused.IsAllowed);
        Assert.Contains("900", refused.Reason, StringComparison.Ordinal);
        // A baseline giving no rows cannot prove that the union is empty.
        Assert.Null(await world.ListAsync(cleo, Rule.Any(Regions, Rule.Baseline())));
        Assert.Null(await world.ListAsync(cleo, Rule.Any(Rule.Baseline(), advised)));
        Assert.Empty(evaluator.Asked);
    }

    /// <summary>Without a hierarchy the grants stay in the query of the list, so their number does not matter.</summary>
    [Fact]
    public async Task Two_thousand_grants_without_a_hierarchy_give_a_complete_list()
    {
        await using var world = await AccessWorld.StartAsync(settings: Settings("accounts", "read", "smp_access via smp_contactid", "account via smp_accountid", "smp_case via smp_accountid"));
        var d = world.Dataverse;
        var ada = world.Contact();
        var expected = new HashSet<Guid>();
        for (var i = 0; i < 2000; i++)
        {
            var account = d.Add("account", new { name = $"account {i}" });
            if (i % 2 == 0) d.Add("smp_access", new { smp_contactid = ada, smp_accountid = account });
            if (i % 5 != 0) continue;
            var row = d.Add("smp_case", new { smp_title = $"case {i}", smp_accountid = account });
            if (i % 2 == 0) expected.Add(row);
        }

        Assert.Equal(200, expected.Count);
        Assert.Equal(expected, await world.ListAsync(ada, Rule.Path("accounts")));
    }

    [Theory]
    [InlineData("smp_case via smp_missing", "Via")]
    [InlineData("smp_case via smp_tagid", "Via")]
    [InlineData("smp_missing via smp_contactid", "To")]
    [InlineData("smp_case via smp_contactid | smp_missing = 1", "smp_missing")]
    [InlineData("smp_case via smp_contactid | smp_title = 1", "smp_title = 1")]
    [InlineData("smp_case via smp_contactid | smp_priority = now", "smp_priority = now")]
    [InlineData("smp_case via smp_contactid | smp_title < now", "smp_title < now")]
    [InlineData("smp_case via smp_contactid | smp_customerid = 11111111-1111-1111-1111-111111111111", "smp_customerid")]
    [InlineData("smp_case via smp_contactid+", "hierarchy")]
    public async Task A_path_that_cannot_work_stops_the_start_and_denies(string step, string named)
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Path("broken")).Handle((_, _, _) => throw new NotSupportedException()),
            settings: Settings("broken", "read", step.StartsWith("smp_missing", StringComparison.Ordinal) ? [step, "smp_case via smp_caseid"] : [step]));
        var report = await world.CheckAsync();
        Assert.Contains(report.Errors, error => error.Contains("Portaqor:AccessPaths:broken", StringComparison.Ordinal) && error.Contains(named, StringComparison.Ordinal));
        var ada = world.Contact();
        Assert.False(await world.MayAsync(Privilege.Read, ada, world.Dataverse.Add("smp_case", new { smp_contactid = ada }), Rule.Path("broken")));
    }

    /// <summary>Fifteen joins are what Dataverse takes. A step over a many-to-many relationship needs two.</summary>
    [Fact]
    public async Task A_path_with_sixteen_joins_stops_the_start()
    {
        async Task<IReadOnlyList<string>> ErrorsAsync(params string[] steps)
        {
            await using var world = await AccessWorld.StartAsync(
                p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Path("long")).Handle((_, _, _) => throw new NotSupportedException()),
                settings: Settings("long", "read", steps));
            return (await world.CheckAsync()).Errors;
        }

        // The first case is one join. Each further step needs only the table of the links, because the tables between them have no conditions.
        string[] many = [.. Enumerable.Range(0, 8).SelectMany(_ => (string[])["smp_tag via smp_case_tag", "smp_case via smp_case_tag"])];
        Assert.Empty(await ErrorsAsync(["smp_case via smp_contactid", .. many[..14]]));
        Assert.Contains(await ErrorsAsync(["smp_case via smp_contactid", .. many]), error => error.Contains("the path needs 17 joins", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_path_leads_only_to_its_own_target_and_only_a_contact()
    {
        await using var world = await AccessWorld.StartAsync(settings: Settings("own", "read", "smp_case via smp_contactid"));
        var ada = world.Contact();
        var mine = world.Dataverse.Add("smp_case", new { smp_contactid = ada });
        var task = world.Dataverse.Add("smp_task", new { smp_contactid = ada });
        Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Path("own")));
        Assert.False(await world.MayAsync(Privilege.Read, ada, task, Rule.Path("own"), "smp_task"));
        Assert.False(await world.MayAsync(Privilege.Read, ada, mine, Rule.Path("missing")));
        Assert.False(await world.MayAsync(Privilege.Read, null, mine, Rule.Path("own")));
    }

    /// <summary>The refused privilege is that of the path, so a rule with two paths does not mix them.</summary>
    [Fact]
    public async Task Two_paths_do_not_lend_each_other_their_rights()
    {
        var settings = Settings("seen", "read", "smp_case via smp_case_contact");
        foreach (var (key, value) in Settings("owned", "write", "smp_case via smp_contactid")) settings[key] = value;
        await using var world = await AccessWorld.StartAsync(settings: settings);
        var d = world.Dataverse;
        var ada = world.Contact();
        Guid seen = d.Add("smp_case", new { smp_title = "seen" }), owned = d.Add("smp_case", new { smp_title = "owned", smp_contactid = ada }), both = d.Add("smp_case", new { smp_title = "both", smp_contactid = ada });
        d.Link("smp_case_contact", seen, ada);
        d.Link("smp_case_contact", both, ada);
        var rule = Rule.Any(Rule.Path("seen"), Rule.Path("owned"));

        Assert.True(await world.MayAsync(Privilege.Read | Privilege.Write, ada, both, rule));
        Assert.False(await world.MayAsync(Privilege.Read | Privilege.Write, ada, seen, rule));
        Assert.False(await world.MayAsync(Privilege.Read | Privilege.Write, ada, owned, rule));
    }
}
