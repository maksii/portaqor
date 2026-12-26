using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.TestKit.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>How long facts live, who clears them, and what happens while Dataverse is away.</summary>
public sealed class FreshnessTests
{
    private static readonly TimeSpan OldEnough = TimeSpan.FromSeconds(61);

    private static CancellationToken Token => AccessWorld.Token;

    private static async Task<(AccessWorld World, Guid Role, Guid Ada, Guid Case)> StartAsync(TimeProvider? time = null, string model = "Standard", Dictionary<string, string?>? settings = null, string? actAs = null)
    {
        var world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers", model == "Enhanced" ? DataModel.Enhanced : DataModel.Standard, model, ActAs: actAs)], time: time, settings: settings);
        var role = world.Site.Role("Agent");
        world.Site.Permission("all", "smp_case", Scope.Global, Rights.All, [role]);
        var ada = world.Contact(null, null, role);
        if (model == "Enhanced") world.Site.MapUser(ada);
        return (world, role, ada, world.Dataverse.Add("smp_case", new { smp_title = "case" }));
    }

    // ------------------------------------------------------------------------------------------------ cost

    /// <summary>
    /// The facts of a portal are read again every half minute. An environment without the tables of one data model must not be asked for them each
    /// time: two requests a second are all that 10,000 idle pages may cost. They can still appear, so they are asked for after an hour.
    /// </summary>
    [Fact]
    public async Task A_data_model_that_is_missing_is_not_asked_about_with_every_read_of_a_portal()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (world, _, ada, row) = await StartAsync(time);
        await using var _w = world;
        var requests = world.Dataverse.Requests;
        int Questions() => requests.Operations.Count(request => request.Address.Contains("powerpagesite", StringComparison.Ordinal) && request.Table == "EntityDefinitions");
        for (var read = 0; read < 4; read++)
        {
            Assert.True(await world.MayAsync(Privilege.Read, ada, row, Rule.Baseline()));
            time.Advance(OldEnough);
        }

        var first = Questions();
        time.Advance(TimeSpan.FromHours(1));
        Assert.True(await world.MayAsync(Privilege.Read, ada, row, Rule.Baseline()));

        Assert.True(first > 0 && Questions() == 2 * first, string.Join('\n', requests.Operations.Where(request => request.Table == "EntityDefinitions")));
    }

    // ------------------------------------------------------------------------------------------------ age

    /// <summary>Role, permission, grant and state of the contact, each changed by somebody else. Nothing tells Portaqor, so only the age helps.</summary>
    [Fact]
    public async Task A_change_that_nobody_announces_counts_after_a_minute_at_the_latest()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (world, role, ada, row) = await StartAsync(time, settings: PathTests.Settings("granted", "read", "smp_access via smp_contactid | statecode = 0", "smp_region via smp_regionid+", "smp_case via smp_regionid"));
        await using var _ = world;
        var d = world.Dataverse;
        var region = d.Add("smp_region", new { smp_name = "Coast" });
        d.Update("smp_case", row, new { smp_regionid = region });
        var grant = d.Add("smp_access", new { smp_contactid = ada, smp_regionid = region });
        var permission = d.Rows("adx_entitypermission").Single().Id;
        (Rule Rule, Action Take, Action Give)[] changes =
        [
            (Rule.Baseline(), () => world.Site.Unassign(ada, role), () => world.Site.Assign(ada, role)),
            (Rule.Roles("Agent"), () => world.Site.SetActive(role, false), () => world.Site.SetActive(role, true)),
            (Rule.Baseline(), () => world.Site.SetRights(permission, Rights.None), () => world.Site.SetRights(permission, Rights.All)),
            (Rule.SignedIn(), () => d.Update("contact", ada, new { statecode = 1, statuscode = 2 }), () => d.Update("contact", ada, new { statecode = 0, statuscode = 1 })),
            (Rule.Path("granted"), () => d.Update("smp_access", grant, new { statecode = 1, statuscode = 2 }), () => d.Update("smp_access", grant, new { statecode = 0, statuscode = 1 })),
        ];
        foreach (var (rule, take, give) in changes)
        {
            Assert.True(await world.MayAsync(Privilege.Read, ada, row, rule));
            take();
            // Somebody who allows no age sees it at once.
            Assert.False((await world.DecideAsync(Ask.Rules(rule, Privilege.Read), ada, row, maxAge: TimeSpan.Zero)).IsAllowed);
            give();
            Assert.True((await world.DecideAsync(Ask.Rules(rule, Privilege.Read), ada, row, maxAge: TimeSpan.Zero)).IsAllowed);
            take();
            time.Advance(OldEnough);
            Assert.False(await world.MayAsync(Privilege.Read, ada, row, rule));
            give();
            time.Advance(OldEnough);
        }
    }

    [Theory]
    [InlineData("Standard", null)]
    [InlineData("Enhanced", null)]
    [InlineData("Enhanced", "PortalUser")]
    public async Task With_known_facts_a_row_costs_one_request_and_a_list_none(string model, string? actAs)
    {
        var settings = PathTests.Settings("granted", "read write", "smp_access via smp_contactid", "smp_region via smp_regionid+", "smp_case via smp_regionid");
        var (world, role, ada, _) = await StartAsync(model: model, settings: settings, actAs: actAs);
        await using var _ = world;
        var d = world.Dataverse;
        var region = d.Add("smp_region", new { smp_name = "Coast" });
        var row = d.Add("smp_case", new { smp_title = "case", smp_regionid = region });
        d.Add("smp_access", new { smp_contactid = ada, smp_regionid = region });
        // A chain over a lookup, so that the permission needs a join.
        world.Site.Permission("tasks", "smp_task", Scope.Parent, Rights.All, [], "smp_case_smp_task", world.Site.Permission("cases", "smp_case", Scope.Account, Rights.All, [role], "smp_account_smp_case"));
        var account = d.Add("account", new { name = "North" });
        d.Update("contact", ada, new { parentcustomerid = new Reference("account", account) });
        d.Update("smp_case", row, new { smp_accountid = account });
        var task = d.Add("smp_task", new { smp_name = "task", smp_caseid = row });
        var write = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        var delete = Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_task", deletesChildRows: true);
        var values = RowValues.From(new { smp_title = "changed" });

        async Task<int> CountAsync(Func<Task> action)
        {
            await action();
            return await d.Requests.CountDuringAsync(action);
        }

        async Task ChangeAsync()
        {
            var call = world.Call(null, ada);
            await world.DecideAsync(write, call, row);
            await world.Access.CheckUpdateAsync(call, write, call.Row!, values, Token);
        }

        async Task RemoveAsync()
        {
            var call = world.Call(null, ada);
            await world.DecideAsync(delete, call, task);
            await world.Access.CheckDeleteAsync(call, delete, call.Row!, Token);
        }

        Assert.Equal(1, await CountAsync(() => world.MayAsync(Privilege.Read, ada, row)));
        // A site that acts as the user of the contact also asks, for a decision to change a row, what Dataverse lets that user do with it.
        var rights = actAs == "PortalUser" ? 1 : 0;
        Assert.Equal(1 + rights, await CountAsync(ChangeAsync));
        Assert.Equal(1 + rights, await CountAsync(RemoveAsync));
        Assert.Equal(1, await CountAsync(() => world.MayAsync(Privilege.Read, ada, row, Rule.Path("granted"))));
        Assert.Equal(1, await CountAsync(() => world.MayAsync(Privilege.Read, ada, row, Rule.All(Rule.Baseline(), Rule.Path("granted"), Rule.Roles("Agent")))));
        // Deciding about a list needs nothing. The list itself is the only request.
        Assert.Equal(0, await CountAsync(() => world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read, target: TargetKind.List), ada)));
        Assert.Equal(1, await CountAsync(() => world.ListAsync(ada, Rule.Path("granted"))));
        Assert.Equal(0, await CountAsync(() => world.DecideAsync(Ask.Rules(Rule.SignedIn(), Privilege.None, null!, TargetKind.None), ada)));
        // No age at all: the site and the contact are asked again, each time, with enhanced authorization together with the user of the contact. A site
        // that acts as that user does not read the record filters, because Dataverse applies them; where the application asks, they are read too.
        Assert.Equal(model == "Enhanced" && actAs is null ? 7 : 3, await CountAsync(() => world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read), ada, row, maxAge: TimeSpan.Zero)));
    }

    /// <summary>The middle of many decisions about lists, which need no request: thirty permissions, a chain of five, an access path and roles.</summary>
    [Fact]
    public async Task A_decision_from_memory_costs_far_less_than_a_millisecond()
    {
        await using var world = await AccessWorld.StartAsync(settings: PathTests.Settings("granted", "read", "smp_access via smp_contactid | statecode = 0", "smp_region via smp_regionid+", "smp_case via smp_regionid"));
        var site = world.Site;
        var role = site.Role("Agent");
        var ada = world.Contact(world.Dataverse.Add("account", new { name = "North" }), null, role);
        for (var i = 0; i < 30; i++) site.Permission($"p{i}", "smp_case", i % 2 == 0 ? Scope.Contact : Scope.Account, Rights.All, [role], i % 2 == 0 ? "smp_contact_smp_case" : "smp_account_smp_case");
        var above = site.Permission("top", "smp_case", Scope.Account, Rights.Read, [role], "smp_account_smp_case");
        for (var i = 0; i < 4; i++) above = site.Permission($"level {i}", "smp_case", Scope.Parent, Rights.Read, [], "smp_case_parent", above);
        var rules = Ask.Rules(Rule.Any(Rule.All(Rule.Baseline(), Rule.Roles("Agent")), Rule.Path("granted")), Privilege.Read, target: TargetKind.List);
        Assert.True((await world.DecideAsync(rules, ada)).IsAllowed);

        var times = new double[3000];
        var requests = await world.Dataverse.Requests.CountDuringAsync(async () =>
        {
            for (var i = 0; i < times.Length; i++)
            {
                var call = world.Call(null, ada);
                var start = Stopwatch.GetTimestamp();
                Assert.True((await world.DecideAsync(rules, call)).IsAllowed);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
        });
        Assert.Equal(0, requests);
        var last = times[1000..];
        Array.Sort(last);
        TestContext.Current.TestOutputHelper!.WriteLine($"Middle {last[1000]:0} microseconds, 95 of 100 below {last[1900]:0}.");
        Assert.InRange(last[1000], 0, 500);
    }

    [Fact]
    public async Task A_hundred_calls_of_a_new_contact_share_the_requests()
    {
        var (world, role, _, row) = await StartAsync();
        await using var _ = world;
        await world.MayAsync(Privilege.Read, world.Contact(), row);
        var ben = world.Contact(null, null, role);
        world.Dataverse.Requests.Clear();
        var answers = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => world.MayAsync(Privilege.Read, ben, row)));
        Assert.All(answers, Assert.True);
        Assert.Single(world.Dataverse.Requests.For("contact"));
        Assert.Single(world.Dataverse.Requests.For("adx_webrole_contact"));
        Assert.Empty(world.Dataverse.Requests.For("adx_webrole"));
    }

    /// <summary>1,200 open pages that ask every 25 seconds, for five minutes.</summary>
    [Fact]
    public async Task Active_contacts_are_refreshed_together_and_nobody_waits()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (world, role, _, row) = await StartAsync(time);
        await using var _ = world;
        var d = world.Dataverse;
        d.Limits.RequestsPerFiveMinutes = int.MaxValue;
        var contacts = Enumerable.Range(0, 1200).Select(_ => world.Contact(null, null, role)).ToList();
        await world.RefreshAsync();
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Read, target: TargetKind.List);
        // They come one after the other in the first 24 seconds. For each of them there is one request.
        var single = 0;
        var most = 0;
        d.Requests.Clear();
        for (var second = 0; second < 300; second++)
        {
            var before = d.Requests.For("contact").Count;
            foreach (var contact in contacts.Where((_, i) => i % 24 == second % 24)) Assert.True((await world.DecideAsync(rules, contact, maxAge: TimeSpan.FromSeconds(30))).IsAllowed);
            var asked = d.Requests.For("contact").Count;
            if (second < 24) single = asked;
            time.Advance(TimeSpan.FromSeconds(1));
            if (second % 2 == 1) await SettledAsync();
            if (second >= 30) most = Math.Max(most, d.Requests.For("contact").Count - before);
        }

        var requests = d.Requests.For("contact").Count - single;
        // 1,200 contacts are three batches, which five minutes need about eleven times each.
        Assert.InRange(single, 1200, 1230);
        Assert.InRange(requests, 25, 60);
        Assert.InRange(most, 0, 2);
        Assert.True(d.Requests.For("adx_entitypermission").Count <= 15);
        Assert.True(await world.MayAsync(Privilege.Read, contacts[0], row));

        async Task SettledAsync()
        {
            // The refresh runs on other threads, on a busy computer long after its timer. While a contact is due it has not run yet. Then it is done
            // when nothing is asked any more.
            await Eventually.TrueAsync(() => world.Get<AccessFacts>().ActiveContacts().All(contact => contact.Left >= TimeSpan.FromSeconds(3.9)));
            for (var (count, same) = (-1, 0); same < 3; same = count == d.Requests.Count ? same + 1 : 0)
            {
                count = d.Requests.Count;
                await Task.Delay(1, Token);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ changes

    [Fact]
    public async Task A_change_through_Portaqor_counts_at_once_here_and_on_the_other_instances()
    {
        var settings = PathTests.Settings("granted", "read", "smp_access via smp_contactid | smp_role = 1", "smp_region via smp_regionid+", "smp_case via smp_regionid");
        var (first, _, ada, row) = await StartAsync(settings: settings);
        await using var _ = first;
        await using var second = await AccessWorld.StartAsync(portals: [new PortalPlan("customers")], settings: settings, like: first);
        await second.RefreshAsync();
        var d = first.Dataverse;
        var region = d.Add("smp_region", new { smp_name = "Coast" });
        d.Update("smp_case", row, new { smp_regionid = region });
        var grant = d.Add("smp_access", new { smp_contactid = ada, smp_regionid = region, smp_role = 1 });
        var environment = first.Environment();
        async Task<(bool, bool)> MayAsync(Rule rule) => (await first.MayAsync(Privilege.Read, ada, row, rule), await second.MayAsync(Privilege.Read, ada, row, rule));

        Assert.Equal((true, true), await MayAsync(Rule.Path("granted")));
        d.Update("smp_access", grant, new { smp_role = 2 });
        first.Access.AccessChanged(environment, "smp_access", grant, ["smp_role"]);
        Assert.Equal((false, false), await MayAsync(Rule.Path("granted")));

        Assert.Equal((true, true), await MayAsync(Rule.SignedIn()));
        d.Update("contact", ada, new { statecode = 1, statuscode = 2 });
        first.Access.AccessChanged(environment, "contact", ada, ["statecode"]);
        Assert.Equal((false, false), await MayAsync(Rule.SignedIn()));
        d.Update("contact", ada, new { statecode = 0, statuscode = 1 });
        await first.Get<IAccessCacheFactory>().Create(first.Call()).ClearContactAsync(ada, Token);
        Assert.Equal((true, true), await MayAsync(Rule.SignedIn()));

        first.Site.SetActive(d.Rows("adx_entitypermission").Single().Id, false);
        await first.Get<IAccessCacheFactory>().Create(first.Call()).ClearSiteAsync("customers", Token);
        Assert.Equal((false, false), await MayAsync(Rule.Baseline()));
        await Assert.ThrowsAsync<ArgumentException>(async () => await first.Get<IAccessCacheFactory>().Create(first.Call()).ClearSiteAsync("unknown", Token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await first.Get<IAccessCacheFactory>().Create(first.Call()).ClearContactAsync(Guid.Empty, Token));
    }

    /// <summary>What no fact depends on clears nothing. Otherwise each new case would make every instance read everything again.</summary>
    [Fact]
    public async Task Changes_that_decide_nothing_clear_nothing()
    {
        var (world, _, ada, row) = await StartAsync(settings: PathTests.Settings("granted", "read", "smp_access via smp_contactid | smp_role = 1", "smp_region via smp_regionid+", "smp_case via smp_regionid"));
        await using var _ = world;
        Assert.False(await world.MayAsync(Privilege.Read, ada, row, Rule.Path("granted")));
        var environment = world.Environment();
        world.Access.AccessChanged(environment, "smp_case", row, ["smp_title", "smp_regionid"]);
        world.Access.AccessChanged(environment, "smp_case", null, null);
        world.Access.AccessChanged(environment, "contact", ada, ["firstname"]);
        world.Access.AccessChanged(environment, "smp_access", null, ["smp_name"]);
        Assert.Empty(world.Bell.Rung);
        world.Access.AccessChanged(environment, "smp_access", null, null);
        world.Access.AccessChanged(environment, "contact", null, null);
        world.Access.AccessChanged(environment, "contact", ada, ["parentcustomerid"]);
        Assert.Equal(["access:path/main/granted", "access:site/main/customers", $"access:contact/main/{ada:D}"], world.Bell.Rung);
    }

    /// <summary>Hints are lost while PostgreSQL is away. After it is back nobody knows which ones, so everything is read again.</summary>
    [Fact]
    public async Task After_the_listener_was_away_everything_is_read_again()
    {
        var (first, role, ada, row) = await StartAsync();
        await using var _ = first;
        await using var second = await AccessWorld.StartAsync(portals: [new PortalPlan("customers")], like: first);
        await second.RefreshAsync();
        Assert.True(await second.MayAsync(Privilege.Read, ada, row));
        first.Bell.Works = false;
        first.Site.Unassign(ada, role);
        first.Access.AccessChanged(first.Environment(), "contact", ada, ["adx_webrole_contact"]);
        Assert.True(await second.MayAsync(Privilege.Read, ada, row));
        second.Bell.Reconnect();
        Assert.False(await second.MayAsync(Privilege.Read, ada, row));
    }

    [Fact]
    public async Task A_strange_hint_is_ignored()
    {
        var (world, _, ada, row) = await StartAsync();
        await using var _ = world;
        await world.RefreshAsync();
        Assert.True(await world.MayAsync(Privilege.Read, ada, row));
        foreach (var hint in new[] { "access:", "access:contact", "access:contact/main/not an id", "access:contact/other/x", "access:site/main/unknown", "access:path/main/unknown", "access:a/b/c/d", "access:unknown/main/x" }) world.Bell.Ring(hint);
        Assert.Equal(1, await world.Dataverse.Requests.CountDuringAsync(async () => Assert.True(await world.MayAsync(Privilege.Read, ada, row))));
    }

    // ------------------------------------------------------------------------------------------------ outages and faults

    [Fact]
    public async Task While_Dataverse_is_away_known_facts_count_until_they_are_too_old_and_then_nobody_is_refused_or_allowed()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (world, _, ada, _) = await StartAsync(time);
        await using var _ = world;
        var list = Ask.Rules(Rule.Baseline(), Privilege.Read, target: TargetKind.List);
        Assert.True((await world.DecideAsync(list, ada)).IsAllowed);
        world.Dataverse.Faults.Add(Fault.Unavailable(), _ => true);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.True((await world.DecideAsync(list, ada)).IsAllowed);
        time.Advance(TimeSpan.FromSeconds(2));
        var late = world.DecideAsync(list, ada);
        // The client asks again after a pause.
        while (!late.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1, Token);
        }

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => late)).Code);
        world.Dataverse.Faults.Clear();
        // The client waits as long as Dataverse has asked for.
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await world.DecideAsync(list, ada)).IsAllowed);
    }

    public static TheoryData<string, string> Faults
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var model in new[] { "Standard", "Enhanced" })
            {
                foreach (var fault in new[] { "error 400", "error 403", "error 404", "error 500", "throttled", "broken JSON", "HTML", "dropped", "fewer parts", "swapped parts", "no rows field", "empty object" }) data.Add(model, fault);
            }

            return data;
        }
    }

    /// <summary>
    /// Every kind of request that Portaqor sends for a decision fails in turn, as long as it is repeated, and in each way. The answer is "no" or "cannot
    /// ask" and never "yes". The next question works.
    /// </summary>
    [Theory]
    [MemberData(nameof(Faults))]
    public async Task A_fault_in_any_request_never_allows(string model, string name)
    {
        var fault = name switch
        {
            "error 400" => Fault.Error(400, "0x80041103", "unknown attribute"),
            "error 403" => Fault.Error(403, "0x80040220", "missing privilege"),
            "error 404" => Fault.Error(404, "0x80040217", "missing"),
            "error 500" => Fault.Error(500, "0x80044150", "a fault in the query"),
            "throttled" => Fault.Throttled(TimeSpan.Zero),
            "broken JSON" => Fault.BrokenJson(),
            "HTML" => Fault.Raw(200, "<html>Sign in</html>"),
            "dropped" => Fault.DropBefore(),
            "fewer parts" => Fault.PartialBatch(1),
            "swapped parts" => Fault.SwappedBatchParts(),
            "no rows field" => Fault.ChangedBody(text => text.Replace("\"value\"", "\"other\"", StringComparison.Ordinal).Replace("\"RolePrivileges\"", "\"other\"", StringComparison.Ordinal)),
            _ => Fault.Raw(200, "{}", "application/json"),
        };
        var settings = PathTests.Settings("granted", "read", "smp_access via smp_contactid | smp_validuntil is null or smp_validuntil > now", "smp_region via smp_regionid+", "smp_case via smp_regionid");
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (world, _, ada, row) = await StartAsync(time, model, settings);
        await using var _ = world;
        var d = world.Dataverse;
        var region = d.Add("smp_region", new { smp_name = "Coast" });
        d.Update("smp_case", row, new { smp_regionid = region });
        d.Add("smp_access", new { smp_contactid = ada, smp_regionid = region });
        var rule = Rule.All(Rule.Baseline(), Rule.Path("granted"), Rule.Roles("Agent"));
        // No age, so everything is asked each time.
        Task<Decision> DecideAsync() => world.DecideAsync(Ask.Rules(rule, Privilege.Read), ada, row, maxAge: TimeSpan.Zero);
        static string Kind(DataverseRequest request) => $"{request.Table}: {string.Join(", ", request.Parts.Select(part => part.Table))}";
        Assert.True((await DecideAsync()).IsAllowed);
        d.Requests.Clear();
        Assert.True((await DecideAsync()).IsAllowed);
        var requests = d.Requests.All.DistinctBy(Kind).ToList();
        // Site, contact, grants with their dates, the regions below, and the row.
        Assert.InRange(requests.Count, 5, 8);

        foreach (var request in requests)
        {
            // A question alone has no parts that could be missing or in the wrong order.
            if (name is "fewer parts" or "swapped parts" && request.Parts.Count < 2) continue;
            var broken = Kind(request);
            d.Faults.Add(fault, other => Kind(other) == broken);
            var decision = DecideAsync();
            while (!decision.IsCompleted)
            {
                // The client repeats some questions after a pause.
                time.Advance(TimeSpan.FromSeconds(2));
                await Task.Delay(1, Token);
            }

            if (await Record.ExceptionAsync(() => decision) is { } exception) Assert.True(exception is PortaqorException { Code: ErrorCode.Unavailable or ErrorCode.Failed or ErrorCode.Limited }, $"{broken}: {exception}");
            else Assert.False((await decision).IsAllowed, $"The row was allowed without an answer to {broken}");
            d.Faults.Clear();
            time.Advance(TimeSpan.FromMinutes(5));
            Assert.True((await DecideAsync()).IsAllowed);
        }

        // Somebody without the role must not get it from an answer that belongs to somebody else.
        Assert.False(await world.MayAsync(Privilege.Read, world.Contact(), row, rule));
    }
}
