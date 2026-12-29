using System.Text.Json.Nodes;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>The table permissions of a portal with the standard permission model: which roles and permissions count, and which rows they give.</summary>
public sealed class BaselineTests : IAsyncLifetime
{
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private PowerPagesSite _site = null!;
    private Guid _role, _north, _south, _ada, _mine, _foreign;

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers"), new PortalPlan("partners", DataModel.Enhanced)]);
        (_d, _site) = (_world.Dataverse, _world.Site);
        _role = _site.Role("Agent");
        _north = _d.Add("account", new { name = "North" });
        _south = _d.Add("account", new { name = "South" });
        _ada = _world.Contact(_north, null, _role);
        _mine = _d.Add("smp_case", new { smp_title = "mine", smp_accountid = _north, smp_contactid = _ada });
        _foreign = _d.Add("smp_case", new { smp_title = "foreign", smp_accountid = _south });
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    /// <summary>Every scope with every privilege alone: it gives its own rows, for that privilege, and nothing else.</summary>
    [Theory]
    [InlineData(Scope.Global, "smp_case", null, true, true)]
    [InlineData(Scope.Contact, "smp_case", "smp_contact_smp_case", true, false)]
    [InlineData(Scope.Account, "smp_case", "smp_account_smp_case", true, false)]
    public async Task A_scope_gives_its_rows_for_exactly_the_privileges_it_names(Scope scope, string table, string? relationship, bool mine, bool foreign)
    {
        Privilege[] all = [Privilege.Read, Privilege.Create, Privilege.Write, Privilege.Delete, Privilege.Append, Privilege.AppendTo];
        var permission = _site.Permission("one", table, scope, Rights.None, [_role], relationship);
        foreach (var given in all)
        {
            _site.SetRights(permission, (Rights)(int)given);
            _world.Get<AccessFacts>().ClearAll();
            foreach (var asked in all)
            {
                Assert.Equal(mine && asked == given, await _world.MayAsync(asked, _ada, _mine));
                Assert.Equal(foreign && asked == given, await _world.MayAsync(asked, _ada, _foreign));
            }
        }
    }

    [Fact]
    public async Task Self_gives_the_contact_and_nobody_else()
    {
        _site.Permission("self", "contact", Scope.Self, Rights.Read | Rights.Write, [_role]);
        var ben = _world.Contact(_north);

        Assert.True(await _world.MayAsync(Privilege.Write, _ada, _ada, table: "contact"));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, ben, table: "contact"));
        Assert.Equal([_ada], (await _world.ListAsync(_ada, table: "contact"))!);
    }

    /// <summary>Two permissions together must not give what neither gives alone: Read everywhere and Write on own rows.</summary>
    [Fact]
    public async Task Rights_of_different_permissions_do_not_add_up_for_one_row()
    {
        _site.Permission("read all", "smp_case", Scope.Global, Rights.Read, [_role]);
        _site.Permission("write own", "smp_case", Scope.Contact, Rights.Write, [_role], "smp_contact_smp_case");
        var both = Ask.Rules(Rule.Baseline(), Privilege.Read | Privilege.Write);

        Assert.True((await _world.DecideAsync(both, _ada, _mine)).IsAllowed);
        Assert.False((await _world.DecideAsync(both, _ada, _foreign)).IsAllowed);
        Assert.Equal(2, (await _world.ListAsync(_ada))!.Count);
    }

    [Fact]
    public async Task Only_active_roles_of_this_site_count_and_everybody_has_the_role_for_signed_in_users()
    {
        _site.Permission("everybody", "smp_case", Scope.Global, Rights.Read, [_site.AuthenticatedUsers]);
        var ben = _world.Contact(_north);
        Assert.True(await _world.MayAsync(Privilege.Read, ben, _mine));

        // The same name on the other site, an inactive role and the role for visitors give nothing here.
        var other = _world.Sites["partners"].Role("Expert");
        var inactive = _site.Role("Retired", active: false);
        _world.Sites["partners"].Assign(ben, other);
        _site.Assign(ben, inactive, _site.AnonymousUsers);
        _site.Permission("expert", "smp_case", Scope.Global, Rights.Write, [_site.Role("Expert"), inactive, _site.AnonymousUsers]);
        _world.Get<AccessFacts>().ClearAll();
        var decision = await _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Write), ben, _mine);
        Assert.False(decision.IsAllowed);
        Assert.Equal(["Authenticated Users"], decision.Authorization.Roles);
        Assert.False(await _world.MayAsync(Privilege.Read, ben, _mine, Rule.Roles("Expert")));
        Assert.False(await _world.MayAsync(Privilege.Read, ben, _mine, Rule.Roles("Retired")));
        Assert.True(await _world.MayAsync(Privilege.Read, ben, _mine, Rule.Roles("Expert"), site: "partners"));
        Assert.True(await _world.MayAsync(Privilege.Read, ben, _mine, Rule.SignedIn()));
    }

    /// <summary>A name that an administrator used twice says nothing about anybody.</summary>
    [Fact]
    public async Task A_role_name_that_exists_twice_refuses_and_is_reported()
    {
        _site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [_role]);
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.Roles("Agent")));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.Roles("agent")));

        _site.Role(" AGENT");
        _world.Get<AccessFacts>().ClearAll();
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.Roles("Agent")));
        var decision = await _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read), _ada, _mine);
        Assert.True(decision.IsAllowed);
        Assert.Equal(["Authenticated Users"], decision.Authorization.Roles);
        Assert.Contains(_world.Get<Notices>().Current, notice => notice.Source == "permissions/customers" && notice.Text.Contains("AGENT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task Only_strict_sites_need_a_role_of_each_level(bool hasParent, bool hasChild, bool strictAllows)
    {
        Guid above = _site.Role("Above"), below = _site.Role("Below");
        var parent = _site.Permission("parent", "account", Scope.Account, Rights.Read, [above], "account_parent_account");
        _d.Update("account", _south, new { parentaccountid = _north });
        _site.Permission("child", "smp_case", Scope.Parent, Rights.Read, [below], "smp_account_smp_case", parent);
        if (hasParent) _site.Assign(_ada, above);
        if (hasChild) _site.Assign(_ada, below);

        Assert.Equal(hasParent, await _world.MayAsync(Privilege.Read, _ada, _foreign));
        Assert.Equal(hasParent ? [_foreign] : [], (await _world.ListAsync(_ada))!);

        await using var strict = await AccessWorld.StartAsync(like: _world, settings: new() { ["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true" });
        Assert.Equal(strictAllows, await strict.MayAsync(Privilege.Read, _ada, _foreign));
        Assert.Equal(strictAllows ? [_foreign] : [], (await strict.ListAsync(_ada))!);
    }

    /// <summary>Three levels. Each one is broken in turn, and the rows of everybody else must never appear instead.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_root_role_reaches_the_leaf_only_while_every_level_is_active(bool staleChildRoles)
    {
        var root = _site.Permission("root", "account", Scope.Contact, Rights.Read, [_role], "account_primary_contact");
        Guid[] middleRoles = staleChildRoles ? [_site.Role("Old middle role")] : [];
        Guid[] leafRoles = staleChildRoles ? [_site.Role("Old leaf role")] : [];
        var middle = _site.Permission("middle", "smp_case", Scope.Parent, Rights.Read, middleRoles, "smp_account_smp_case", root);
        var leaf = _site.Permission("leaf", "smp_task", Scope.Parent, Rights.Read | Rights.Write, leafRoles, "smp_case_smp_task", middle);
        _d.Update("account", _north, new { primarycontactid = _ada });
        var task = _d.Add("smp_task", new { smp_name = "mine", smp_caseid = _mine });
        _d.Add("smp_task", new { smp_name = "foreign", smp_caseid = _foreign });
        _d.Add("smp_task", new { smp_name = "of nobody" });

        async Task<bool> WorksAsync()
        {
            _world.Get<AccessFacts>().ClearAll();
            var list = (await _world.ListAsync(_ada, table: "smp_task"))!;
            var may = await _world.MayAsync(Privilege.Write, _ada, task, table: "smp_task");
            Assert.Equal(may ? [task] : [], list);
            return may;
        }

        Assert.True(await WorksAsync());
        foreach (var level in new[] { root, middle, leaf })
        {
            _site.SetActive(level, false);
            Assert.False(await WorksAsync());
            _site.SetActive(level, true);
            Assert.True(await WorksAsync());
        }
    }

    /// <summary>
    /// A parent gives its scope, its state and its web role, and none of its rights. Read is left out at each level and at both, for each right of
    /// the last level: as a list and for one row. The parents themselves stay closed.
    /// </summary>
    [Theory]
    [InlineData(Rights.None, Rights.Read)]
    [InlineData(Rights.Read, Rights.None)]
    [InlineData(Rights.None, Rights.None)]
    [InlineData(Rights.Write, Rights.All & ~Rights.Read)]
    [InlineData(Rights.Create, Rights.Create)]
    [InlineData(Rights.All & ~Rights.Read, Rights.Write)]
    public async Task A_parent_needs_no_Read_and_stays_closed_without_it(Rights above, Rights between)
    {
        var root = _site.Permission("root", "account", Scope.Contact, above, [_role], "account_primary_contact");
        var middle = _site.Permission("middle", "smp_case", Scope.Parent, between, [], "smp_account_smp_case", root);
        _site.Permission("leaf", "smp_task", Scope.Parent, Rights.All, [], "smp_case_smp_task", middle);
        _d.Update("account", _north, new { primarycontactid = _ada });
        var task = _d.Add("smp_task", new { smp_name = "mine", smp_caseid = _mine });
        var other = _d.Add("smp_task", new { smp_name = "foreign", smp_caseid = _foreign });
        _d.Add("smp_task", new { smp_name = "of nobody" });

        Assert.Equal([task], (await _world.ListAsync(_ada, table: "smp_task"))!);
        foreach (var privilege in new[] { Privilege.Read, Privilege.Create, Privilege.Write, Privilege.Delete, Privilege.Append, Privilege.AppendTo })
        {
            Assert.True(await _world.MayAsync(privilege, _ada, task, table: "smp_task"), $"{privilege}");
            Assert.False(await _world.MayAsync(privilege, _ada, other, table: "smp_task"), $"{privilege} of a foreign row");
        }

        foreach (var (table, id, rights, mine) in new[] { ("account", _north, above, _north), ("smp_case", _mine, between, _mine) })
        {
            var reads = rights.HasFlag(Rights.Read);
            Assert.Equal(reads, await _world.MayAsync(Privilege.Read, _ada, id, table: table));
            Assert.Equal(reads ? [mine] : [], await _world.ListAsync(_ada, table: table) ?? []);
        }

        Assert.DoesNotContain(_world.Get<Notices>().Current.Concat(_world.Get<Notices>().Unused), notice => notice.Text.Contains("grants nothing", StringComparison.Ordinal));
    }

    /// <summary>The other scopes of a parent without a right of its own: they still decide which rows are reached.</summary>
    [Theory]
    [InlineData(Scope.Global)]
    [InlineData(Scope.Account)]
    [InlineData(Scope.Contact)]
    public async Task The_scope_of_a_parent_without_Read_still_filters_its_child_rows(Scope scope)
    {
        var relationship = scope switch { Scope.Account => "account_parent_account", Scope.Contact => "account_primary_contact", _ => null };
        _d.Update("account", _south, new { primarycontactid = _ada });
        _d.Update("account", _north, new { parentaccountid = _north });
        var parent = _site.Permission("accounts", "account", scope, Rights.None, [_role], relationship);
        _site.Permission("cases", "smp_case", Scope.Parent, Rights.Read, [], "smp_account_smp_case", parent);
        _d.Add("smp_case", new { smp_title = "of no account" });

        var expected = scope switch { Scope.Account => new[] { _mine }, Scope.Contact => [_foreign], _ => [_mine, _foreign] };
        Assert.Equal(expected.Order(), (await _world.ListAsync(_ada))!.Order());
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _north, table: "account"));
        Assert.Empty(await _world.ListAsync(_ada, table: "account") ?? []);
    }

    /// <summary>What a parent is still asked for: a web role, also without Read. Recorded on a hosted portal as a refusal.</summary>
    [Fact]
    public async Task A_parent_without_a_web_role_of_the_contact_closes_its_child_rows()
    {
        var nobody = _site.Permission("nobody", "account", Scope.Global, Rights.All, []);
        _site.Permission("below nobody", "smp_case", Scope.Parent, Rights.Read, [_role], "smp_account_smp_case", nobody);
        var theirs = _site.Permission("theirs", "account", Scope.Global, Rights.All & ~Rights.Read, [_site.Role("Manager")]);
        _site.Permission("below theirs", "smp_case", Scope.Parent, Rights.Read, [_role], "smp_account_smp_case", theirs);

        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
        Assert.Empty((await _world.ListAsync(_ada))!);
    }

    /// <summary>A many-to-many relationship below a parent without Read, and notes below one: the file rules of a record still ask for Read on it.</summary>
    [Fact]
    public async Task Rows_of_a_many_to_many_relationship_and_notes_are_read_below_a_parent_without_Read()
    {
        var cases = _site.Permission("cases", "smp_case", Scope.Account, Rights.None, [_role], "smp_account_smp_case");
        _site.Permission("tags", "smp_tag", Scope.Parent, Rights.Read, [], "smp_case_tag", cases);
        _site.Permission("notes", "annotation", Scope.Parent, Rights.Read, [], "smp_case_Annotations", cases);
        Guid tag = _d.Add("smp_tag", new { smp_name = "mine" }), other = _d.Add("smp_tag", new { smp_name = "foreign" });
        _d.Link("smp_case_tag", _mine, tag);
        _d.Link("smp_case_tag", _foreign, other);
        var note = _d.Add("annotation", new { subject = "mine", objectid = new Reference("smp_case", _mine) });
        _d.Add("annotation", new { subject = "foreign", objectid = new Reference("smp_case", _foreign) });

        Assert.Equal([tag], (await _world.ListAsync(_ada, table: "smp_tag"))!);
        Assert.Equal([note], (await _world.ListAsync(_ada, table: "annotation"))!);
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
        Assert.Empty(await _world.ListAsync(_ada) ?? []);
    }

    /// <summary>A Global parent without Read opens its child rows to whoever has its role, so staff hear of it where the role is everybody.</summary>
    [Fact]
    public async Task Staff_hear_of_a_Global_parent_without_Read_whose_children_everybody_reads()
    {
        var parent = _site.Permission("accounts", "account", Scope.Global, Rights.None, [_site.AuthenticatedUsers]);
        _site.Permission("cases", "smp_case", Scope.Parent, Rights.Read, [], "smp_account_smp_case", parent);

        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _foreign));
        // This world has no registration, so none uses the table.
        Assert.Contains(_world.Get<Notices>().Unused, notice => notice.Source == "permissions/customers"
            && notice.Text.Contains("'accounts'", StringComparison.Ordinal) && notice.Text.Contains("child permissions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Account_access_uses_the_parent_customer_only_when_it_is_an_account()
    {
        _site.Permission("company", "smp_case", Scope.Account, Rights.Read, [_role], "smp_account_smp_case");
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine));

        var child = _d.Add("contact", new { lastname = "Below Ada", parentcustomerid = new Reference("contact", _ada) });
        _site.Assign(child, _role);
        Assert.False(await _world.MayAsync(Privilege.Read, child, _mine));
        Assert.False(await _world.MayAsync(Privilege.Read, _world.Contact(null, null, _role), _mine));
    }

    /// <summary>"Not empty" on a lookup to several tables would show the notes of every table.</summary>
    [Fact]
    public async Task Notes_below_cases_do_not_show_notes_of_accounts()
    {
        var cases = _site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [_role]);
        _site.Permission("notes", "annotation", Scope.Parent, Rights.Read, [], "smp_case_Annotations", cases);
        var own = _d.Add("annotation", new { subject = "case", objectid = new Reference("smp_case", _foreign) });
        var other = _d.Add("annotation", new { subject = "account", objectid = new Reference("account", _north) });

        Assert.Equal([own], (await _world.ListAsync(_ada, table: "annotation"))!);
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, other, table: "annotation"));
    }

    [Fact]
    public async Task A_parent_permission_without_a_relationship_gives_nothing()
    {
        var parent = _site.Permission("accounts", "account", Scope.Global, Rights.Read, [_role]);
        _site.Permission("none", "smp_case", Scope.Parent, Rights.Read, [], null, parent);
        _site.Permission("wrong", "smp_case", Scope.Parent, Rights.Read, [], "smp_missing", parent);

        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
        Assert.Empty((await _world.ListAsync(_ada))!);
    }

    [Fact]
    public async Task Without_a_permission_nothing_is_sent_to_Dataverse()
    {
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Read, target: TargetKind.List);

        Assert.Equal(0, await _d.Requests.CountDuringAsync(async () =>
        {
            Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
            var decision = await _world.DecideAsync(rules, _ada);
            Assert.IsType<RowAccess.Refused>(decision.Access);
            Assert.Empty((await _world.ListAsync(_ada))!);
        }));
    }

    [Fact]
    public async Task An_inactive_or_unknown_contact_has_nothing_not_even_as_signed_in()
    {
        _site.Permission("everybody", "smp_case", Scope.Global, Rights.All, [_site.AuthenticatedUsers, _role]);
        _d.Update("contact", _ada, new { statecode = 1, statuscode = 2 });
        foreach (var contact in new[] { _ada, Guid.CreateVersion7() })
        {
            foreach (var rule in new[] { Rule.Baseline(), Rule.SignedIn(), Rule.Roles("Agent"), Rule.Any(Rule.SignedIn(), Rule.Baseline()) })
            {
                Assert.False(await _world.MayAsync(Privilege.Read, contact, _mine, rule));
                Assert.Null(await _world.ListAsync(contact, rule));
            }
        }
    }

    /// <summary>The links of roles come from the content of a permission. The table of the relationship can say something else.</summary>
    [Fact]
    public async Task On_the_enhanced_data_model_only_an_exact_content_counts()
    {
        var site = _world.Sites["partners"];
        var role = site.Role("Partner");
        site.Assign(_ada, role);
        var good = $$"""{"entityname":"good","entitylogicalname":"smp_case","scope":756150000,"read":true,"adx_entitypermission_webrole":["{{role}}"]}""";
        string[] broken =
        [
            "", "null", "[]", "not json", good[..^3],
            good.Replace("\"read\":true", "\"read\":\"true\"", StringComparison.Ordinal),
            good.Replace("\"read\":true", "\"read\":true,\"read\":true", StringComparison.Ordinal),
            good.Replace("756150000", "756150009", StringComparison.Ordinal),
            good.Replace("756150000", "\"756150000\"", StringComparison.Ordinal),
            good.Replace("smp_case", "*", StringComparison.Ordinal),
            good.Replace("smp_case", "", StringComparison.Ordinal),
            good.Replace(role.ToString("D"), "Partner", StringComparison.Ordinal),
            good.Replace("adx_entitypermission_webrole", "webroles", StringComparison.Ordinal),
            good.Replace($"[\"{role}\"]", "[]", StringComparison.Ordinal),
            good.Replace(role.ToString("D"), site.Role("Somebody else").ToString("D"), StringComparison.Ordinal),
            good.Replace("\"read\":true", "\"read\":false", StringComparison.Ordinal),
            good.Replace("\"read\":true,", "", StringComparison.Ordinal),
        ];
        foreach (var content in broken)
        {
            var id = site.PermissionWithContent("broken", content);
            _world.Get<AccessFacts>().ClearAll();
            Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, site: "partners"), content);
            _d.Delete("powerpagecomponent", id);
        }

        site.PermissionWithContent("good", good);
        _world.Get<AccessFacts>().ClearAll();
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, site: "partners"));

        // One that cannot be read does not take the others away, and staff hear about it.
        site.PermissionWithContent("broken", "not json");
        // So does one that lacks a property.
        site.PermissionWithContent("no roles", good.Replace("adx_entitypermission_webrole", "webroles", StringComparison.Ordinal));
        site.PermissionWithContent("no table", good.Replace("entitylogicalname", "table", StringComparison.Ordinal));
        _world.Get<AccessFacts>().ClearAll();
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, site: "partners"));
        Assert.Contains(_world.Get<Notices>().Current, notice => notice.Source == "permissions/partners" && notice.Text.Contains("is ignored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Global_permissions_for_visitors_or_everybody_are_reported_and_those_of_a_named_role_are_not()
    {
        _site.Permission("for visitors", "smp_case", Scope.Global, Rights.Read, [_site.AnonymousUsers]);
        _site.Permission("for everybody", "smp_task", Scope.Global, Rights.Read, [_site.AuthenticatedUsers]);
        _site.Permission("for agents", "smp_tag", Scope.Global, Rights.Read, [_role]);
        _site.Permission("own", "smp_step", Scope.Contact, Rights.Read, [_site.AuthenticatedUsers], "smp_contact_smp_task");

        Assert.Empty((await _world.CheckAsync()).Errors);
        var notices = _world.Get<Notices>().Unused.Where(notice => notice.Text.Contains("opens every row", StringComparison.Ordinal)).Select(notice => notice.Text).ToList();
        Assert.Equal(2, notices.Count);
        Assert.Contains(notices, text => text.Contains("'for visitors'", StringComparison.Ordinal) && text.Contains("not signed in", StringComparison.Ordinal));
        Assert.Contains(notices, text => text.Contains("'for everybody'", StringComparison.Ordinal) && text.Contains("everybody who is signed in", StringComparison.Ordinal));
        Assert.Contains("opens every row", _world.Logs.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A real site has 11 levels, and 16 are accepted. The tables in between are not joined, so the query stays small.</summary>
    [Theory]
    [InlineData(16, true)]
    [InlineData(17, false)]
    public async Task Chains_have_up_to_sixteen_levels(int levels, bool works)
    {
        var parent = _site.Permission("level 1", "smp_case", Scope.Contact, Rights.Read, [_role], "smp_contact_smp_case");
        for (var level = 2; level <= levels; level++) parent = _site.Permission($"level {level}", "smp_case", Scope.Parent, Rights.Read, [], "smp_case_parent", parent);
        var row = _mine;
        for (var level = 2; level <= levels; level++) row = _d.Add("smp_case", new { smp_title = $"case {level}", smp_parentcaseid = row });

        // Row 16 is reached only by the permission of level 16, over 15 lookups.
        Assert.Equal(works || levels > 16, await _world.MayAsync(Privilege.Read, _ada, _mine));
        Assert.Equal(works, await _world.MayAsync(Privilege.Read, _ada, row));
        Assert.Equal(Math.Min(levels, 16), (await _world.ListAsync(_ada))!.Count);
    }

    [Fact]
    public async Task Every_decision_records_rule_version_outcome_and_the_age_of_the_facts()
    {
        _site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [_role], "smp_contact_smp_case");
        await _world.MayAsync(Privilege.Read, _ada, _mine);
        await _world.MayAsync(Privilege.Read, _ada, _foreign);

        var records = _world.Logs.Entries.Where(entry => entry.Contains("operation test", StringComparison.Ordinal)).ToList();
        Assert.Matches("allowed by baseline, permissions [0-9a-f]{8}, facts [0-9]+ ms old", Assert.Single(records, record => record.Contains(" allowed ", StringComparison.Ordinal)));
        var denied = Assert.Single(records, record => record.Contains(" denied ", StringComparison.Ordinal));
        Assert.Matches("denied by baseline, permissions [0-9a-f]{8}, facts [0-9]+ ms old. No row with this ID fits the rules", denied);
        Assert.StartsWith("Information", denied, StringComparison.Ordinal);
        Assert.All(records, record => Assert.DoesNotContain(_ada.ToString("D"), record, StringComparison.Ordinal));
    }
}
