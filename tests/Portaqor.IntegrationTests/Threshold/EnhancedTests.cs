using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Sites with enhanced authorization: a row is given when the table permissions allow it and Dataverse gives it to the user that Power Pages made
/// for the contact, whom Portaqor acts as. A list that mixes the baseline with another rule is asked as the application, with the record filters of the
/// security roles that Power Pages generated.
/// </summary>
public class EnhancedTests : IAsyncLifetime
{
    /// <summary>What the settings of the site say. <see cref="EnhancedAsUserTests"/> runs everything again as the user of the contact.</summary>
    protected virtual string? ActAs => null;

    private bool Acts => ActAs is "PortalUser";

    private Guid ApplicationUser => _d.Applications.Single(entry => entry.Name == "pages").UserId;

    private readonly Evaluator _evaluator = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private PowerPagesSite _site = null!;
    private Guid _role, _north, _south, _ada, _user, _mine, _foreign;

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: ActAs), new PortalPlan("classic")], time: _time,
            settings: PathTests.Settings("granted", "read write create append appendTo", "smp_access via smp_contactid", "account via smp_accountid", "smp_case via smp_accountid"), services: services => services.AddSingleton(_evaluator),
            prepare: d =>
            {
                d.Table("smp_Vault", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_vault").Text("smp_Code").Secured("smp_code"), name: "smp_Name");
                d.Table("Task", t => t.Lookup("RegardingObjectId", "account", "Account_Tasks").Activity(), name: "Subject", id: "ActivityId");
                d.Table("Email", t => t.Lookup("RegardingObjectId", "account", "Account_Emails").Activity(), name: "Subject", id: "ActivityId");
                d.Table("smp_Purchase", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_purchase").PrivilegesNamed("Order"), name: "smp_Name");
                d.Table("smp_Unnamed", t => t.Lookup("smp_AccountId", "account", "smp_account_smp_unnamed").PrivilegesNamed(null), name: "smp_Name");
            });
        (_d, _site) = (_world.Dataverse, _world.Sites["enhanced"]);
        _role = _site.Role("Agent");
        _north = _d.Add("account", new { name = "North" });
        _south = _d.Add("account", new { name = "South" });
        _ada = _world.Contact(_north, "enhanced", _role);
        _user = _site.MapUser(_ada);
        _mine = _d.Add("smp_case", new { smp_title = "mine", smp_accountid = _north, smp_priority = 1 });
        _foreign = _d.Add("smp_case", new { smp_title = "foreign", smp_accountid = _south, smp_priority = 1 });
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return _world.DisposeAsync();
    }

    private Guid Own(Rights rights = Rights.All) => _site.Permission("own", "smp_case", Scope.Account, rights, [_role], "smp_account_smp_case");

    /// <summary>False also when Dataverse refuses the user of the contact.</summary>
    private async Task<bool> MayAsync(Privilege privilege, Guid id, Rule? rule = null)
    {
        try
        {
            return await _world.MayAsync(privilege, _ada, id, rule, site: "enhanced");
        }
        catch (PortaqorException refusal) when (refusal.Code is ErrorCode.Denied)
        {
            return false;
        }
    }

    /// <summary>Nothing is granted by the path, so the rows are those of the baseline, and the list is one that asks as the application.</summary>
    private static Rule Mixed => Rule.Any(Rule.Baseline(), Rule.Path("granted"));

    private Task<HashSet<Guid>?> MixedListAsync() => ListAsync(Mixed);

    private Task<Decision> MixedAsync(string table = "smp_case") => _world.DecideAsync(Ask.Rules(Mixed, Privilege.Read, table, TargetKind.List), _ada, site: "enhanced");

    private Task<HashSet<Guid>?> ListAsync(Rule? rule = null) => _world.ListAsync(_ada, rule, site: "enhanced");

    private Task<Decision> ReadAsync(Guid? row = null, string table = "smp_case") => _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read, table), _ada, row ?? _mine, "enhanced");

    /// <summary>The next call reads everything again.</summary>
    private void Forget() => _world.Get<AccessFacts>().ClearAll();

    private static void IsDenied(PortaqorException? refusal) => Assert.Equal(ErrorCode.Denied, refusal?.Code);

    /// <summary>A header cannot ride along: the connections are Portaqor's own, and they pass on nothing of the trace of whoever calls.</summary>
    [Fact]
    public async Task No_header_of_the_caller_reaches_Dataverse()
    {
        Own();
        using var activity = new System.Diagnostics.Activity("handler").Start();
        activity.AddBaggage("MSCRMCallerID", Guid.CreateVersion7().ToString("D"));
        var before = _d.Requests.Count;

        Assert.True(await MayAsync(Privilege.Read, _mine));

        var sent = _d.Requests.Operations.Where(request => request.Number > before).ToList();
        // Only a site that acts as the users of its contacts names one.
        Assert.Equal(Acts, sent.Any(request => request.Headers.ContainsKey("MSCRMCallerID")));
        Assert.All(sent, request =>
        {
            Assert.DoesNotContain(request.Headers.Keys, name => name is "CallerObjectId" or "baggage" or "Correlation-Context" or "traceparent");
            if (request.Headers.TryGetValue("MSCRMCallerID", out var acting)) Assert.Equal(_user.ToString("D"), acting);
        });
    }

    [Fact]
    public async Task Rows_are_asked_as_the_user_of_the_contact_and_a_warm_check_costs_one_request()
    {
        Own();
        Assert.True(await MayAsync(Privilege.Read, _mine));
        Assert.False(await MayAsync(Privilege.Read, _foreign));
        Assert.Equal([_mine], (await ListAsync())!);
        Assert.All(_d.Requests.Operations, request =>
        {
            // Rows of the contact as its user, where the site does that. Contacts, mappings, roles, permissions and filters as the application.
            Assert.Equal(Acts && request.Table == "smp_case" && request.Method == "GET" && !request.Address.StartsWith("EntityDefinitions", StringComparison.Ordinal), request.ActingUser == _user);
            Assert.Equal(request.ActingUser == _user, request.Headers.ContainsKey("MSCRMCallerID"));
        });

        // Contact, mapped user, permissions and filters are remembered.
        Assert.Equal(1, await _d.Requests.CountDuringAsync(async () => Assert.True(await MayAsync(Privilege.Read, _mine))));
        Assert.Equal(1, await _d.Requests.CountDuringAsync(async () => Assert.Equal([_mine], (await ListAsync())!)));
        // As the user, Dataverse applies the filters, so none is read for a single row.
        Assert.Equal(Acts, !_d.Requests.Operations.Any(request => request.Table == "recordfilter"));
    }

    /// <summary>A role is missing: every answer says so, and nothing is asked with the rights of the application instead.</summary>
    [Theory]
    [InlineData("prvActOnBehalfOfAnotherUser", "0x8004a110")]
    [InlineData("prvPortalApplication", "0x8004d24b")]
    public async Task Without_the_role_nothing_is_read_or_written_and_there_is_no_other_way(string privilege, string number)
    {
        Own();
        _d.Role("Portaqor").Revoke(privilege);
        if (!Acts)
        {
            // Nothing needs the privilege: nobody is named.
            Assert.True(await MayAsync(Privilege.Read, _mine));
            Assert.Equal([_mine], (await ListAsync())!);
            Assert.Null(await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _mine, new { smp_title = "changed" }, "enhanced"));
            Assert.DoesNotContain(_d.Requests.Operations, request => request.Headers.ContainsKey("MSCRMCallerID"));
            return;
        }

        foreach (var ask in new Func<Task>[] { () => ReadAsync(), () => ListAsync(), () => _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _mine, new { smp_title = "changed" }, "enhanced") })
        {
            var refused = await Assert.ThrowsAsync<PortaqorException>(ask);
            Assert.Equal(ErrorCode.Unavailable, refused.Code);
            Assert.Contains("Portaqor Act For Contacts", refused.Message, StringComparison.Ordinal);
            Assert.Contains(number, refused.Message, StringComparison.Ordinal);
        }

        var rows = _d.Requests.Operations.Where(request => request.Table == "smp_case" && !request.Address.StartsWith("EntityDefinitions", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, request => Assert.Equal((403, true), (request.Status, request.Headers.ContainsKey("MSCRMCallerID"))));
        Assert.Equal("mine", _d.Find("smp_case", _mine)!["smp_title"]);
    }

    [Theory]
    [InlineData("none", "no mapped user")]
    [InlineData("other site", "no mapped user")]
    [InlineData("two", "several mapped users")]
    [InlineData("second without user", "several mapped users")]
    [InlineData("inactive", "no mapped user")]
    [InlineData("staff user", "not managed by the system")]
    [InlineData("other type", "not managed by the system")]
    [InlineData("disabled", "disabled")]
    [InlineData("without user", "missing")]
    [InlineData("without site", "no mapped user")]
    [InlineData("shared", "mapped to another contact")]
    public async Task Only_exactly_one_right_user_of_this_site_counts(string mapping, string reason)
    {
        Own();
        var ben = _world.Contact(_north, "enhanced", _role);
        switch (mapping)
        {
            case "other site": _d.Add("powerpagesusermapping", new { contact = ben, systemuser = _user, siteid = Guid.CreateVersion7() }); break;
            case "two": _site.MapUser(ben); _site.MapUser(ben); break;
            case "second without user": _site.MapUser(ben); _site.AddMapping(ben, null); break;
            case "inactive": _site.MapUser(ben, active: false); break;
            case "staff user": _site.MapUser(ben, userType: 0); break;
            case "other type": _site.MapUser(ben, userType: 2); break;
            case "disabled": _site.MapUser(ben, disabled: true); break;
            case "without user": _site.AddMapping(ben, null); break;
            // Another site of the environment could be meant, so an empty site says nothing.
            case "without site": _site.MapUser(ben, withSite: false); _d.Add("powerpagesite", new { name = "second", datamodelversion = "2.0", enhancedauthorization = 3 }); break;
            // Ben's user is Ada's: its roles and filters are not Ben's.
            case "shared": _site.AddMapping(ben, _user); break;
        }

        _d.Requests.Clear();
        var decision = await _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read), ben, _mine, "enhanced");
        Assert.False(decision.IsAllowed);
        Assert.Contains(reason, decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await _world.ListAsync(ben, site: "enhanced"));
        Assert.DoesNotContain(_d.Requests.Operations, request => request.Table == "smp_case");
        if (mapping == "shared") Assert.False(await MayAsync(Privilege.Read, _mine));
    }

    /// <summary>
    /// With enhanced authorization the table permissions are a second condition, and it asks a parent for its scope and role alone. Dataverse
    /// decides by what the portal generated. What it generates below a parent without Read is not known, so here it keeps what it generated before.
    /// </summary>
    [Fact]
    public async Task The_table_permissions_ask_a_parent_for_no_Read()
    {
        var parent = Own();
        _site.Permission("tasks", "smp_task", Scope.Parent, Rights.Read, [], "smp_case_smp_task", parent);
        var (task, other) = (_d.Add("smp_task", new { smp_name = "mine", smp_caseid = _mine }), _d.Add("smp_task", new { smp_name = "foreign", smp_caseid = _foreign }));
        Assert.True((await ReadAsync(task, "smp_task")).IsAllowed);

        _site.Lagging = true;
        _site.SetRights(parent, Rights.All & ~Rights.Read);
        Forget();

        Assert.True((await ReadAsync(task, "smp_task")).IsAllowed);
        Assert.False((await ReadAsync(other, "smp_task")).IsAllowed);
        Assert.Equal([task], (await _world.ListAsync(_ada, table: "smp_task", site: "enhanced"))!);
        Assert.False((await ReadAsync(_mine)).IsAllowed);
        Assert.Empty(await ListAsync() ?? []);
    }

    [Fact]
    public async Task An_empty_site_of_a_mapping_counts_only_when_no_other_site_can_be_meant()
    {
        Own();
        var ben = _world.Contact(_north, "enhanced", _role);
        _site.MapsWithoutSite = true;
        _site.MapUser(ben, withSite: false);
        Assert.True(await _world.MayAsync(Privilege.Read, ben, _mine, site: "enhanced"));
    }

    [Fact]
    public async Task The_contact_must_be_active_as_well()
    {
        Own();
        _d.Update("contact", _ada, new { statecode = 1, statuscode = 2 });
        Assert.False(await MayAsync(Privilege.Read, _mine));
        Assert.Null(await ListAsync());
    }

    [Theory]
    [InlineData("Standard", 3)]
    [InlineData("Enhanced", 0)]
    [InlineData("Enhanced", 1)]
    [InlineData("Standard", 1)]
    [InlineData("Enhanced", 2)]
    [InlineData("Standard", 2)]
    [InlineData("Enhanced", 7)]
    [InlineData("Standard", 7)]
    public async Task A_portal_in_another_state_refuses_the_baseline_and_keeps_paths_and_evaluators(string model, int state)
    {
        await using var world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("site", DataModel.Enhanced, model, state)], settings: PathTests.Settings("own", "read", "smp_case via smp_contactid"), services: services => services.AddSingleton(_evaluator));
        var role = world.Site.Role("Agent");
        world.Site.Permission("all", "smp_case", Scope.Global, Rights.All, [role]);
        var ada = world.Contact(null, null, role);
        world.Site.MapUser(ada);
        var mine = world.Dataverse.Add("smp_case", new { smp_contactid = ada });
        _evaluator.Gives(AccessAnswer.AllowOnly(mine));

        Assert.Empty((await world.CheckAsync()).Errors);
        var decision = await world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Read), ada, mine);
        Assert.False(decision.IsAllowed);
        Assert.Contains("The baseline is refused", decision.Reason, StringComparison.Ordinal);
        Assert.Null(await world.ListAsync(ada));
        Assert.Contains(world.Get<Notices>().Current, notice => notice.Source == "permissions/site" && notice.Text.Contains("The baseline is refused", StringComparison.Ordinal));

        Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Path("own")));
        Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Custom<Evaluator>()));
        Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Roles("Agent")));
        Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Any(Rule.Baseline(), Rule.Path("own"))));
        Assert.False(await world.MayAsync(Privilege.Read, ada, mine, Rule.All(Rule.Baseline(), Rule.Path("own"))));
    }

    /// <summary>The start goes on, because other rules work. Its own notice ends with the problem, so the one of the start must not repeat it.</summary>
    [Fact]
    public async Task A_wrong_permission_model_is_a_warning_of_the_start()
    {
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("site", DataModel.Enhanced), new PortalPlan("other", DataModel.Enhanced)]);
        Assert.Empty((await world.CheckAsync()).Known);

        world.Site.SetEnhancedAuthorization(3);
        var report = await world.CheckAsync();
        Assert.Equal(["The site 'site': The baseline is refused: PermissionModel is Standard, but this portal uses enhanced authorization."], report.Known);
        Assert.Empty(report.Errors);
        Assert.DoesNotContain(report.Warnings, warning => warning.Contains("PermissionModel", StringComparison.Ordinal));
        Assert.Single(world.Get<Notices>().Current, notice => notice.Text.Contains("PermissionModel", StringComparison.Ordinal));

        world.Site.SetEnhancedAuthorization(0);
        Assert.Empty((await world.CheckAsync()).Known);
        Assert.DoesNotContain(world.Get<Notices>().Current, notice => notice.Text.Contains("PermissionModel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_portal_that_is_switched_while_Portaqor_runs_is_refused_after_the_next_reading()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("site", DataModel.Enhanced)], time: time);
        var role = world.Site.Role("Agent");
        world.Site.Permission("all", "smp_case", Scope.Global, Rights.All, [role]);
        var ada = world.Contact(null, null, role);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "case" });
        Assert.True(await world.MayAsync(Privilege.Read, ada, row));

        foreach (var (state, works) in new (int?, bool)[] { (1, false), (3, false), (null, true), (2, false), (0, true) })
        {
            world.Site.SetEnhancedAuthorization(state);
            time.Advance(TimeSpan.FromSeconds(61));
            Assert.Equal(works, await world.MayAsync(Privilege.Read, ada, row));
        }
    }

    /// <summary>As measured: update and delete follow the filters of their own privileges, and the records must allow as well.</summary>
    [Theory]
    [InlineData(Privilege.Write, Rights.Write)]
    [InlineData(Privilege.Delete, Rights.Delete)]
    public async Task A_row_is_written_by_the_filter_of_its_privilege_and_the_table_permissions(Privilege privilege, Rights right)
    {
        var own = Own();
        Assert.True(await MayAsync(privilege, _mine));
        Assert.False(await MayAsync(privilege, _foreign));

        _site.Lagging = true;
        _site.SetPrivilege(_role, right, "smp_case", null);
        Forget();
        Assert.False(await MayAsync(privilege, _mine));
        Assert.True(await MayAsync(Privilege.Read, _mine));

        _site.Lagging = false;
        _site.SetActive(own, true);
        Forget();
        Assert.True(await MayAsync(privilege, _mine));
        _site.Lagging = true;
        _site.SetActive(own, false);
        Forget();
        Assert.False(await MayAsync(privilege, _mine));
    }

    [Fact]
    public async Task An_update_and_a_delete_go_through_and_stay_within_the_rows_of_the_contact()
    {
        Own();
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        Assert.Null(await _world.UpdateAsync(rules, _ada, _mine, new { smp_title = "changed" }, "enhanced"));
        IsDenied(await _world.UpdateAsync(rules, _ada, _foreign, new { smp_title = "changed" }, "enhanced"));
        var delete = Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true);
        IsDenied(await _world.DeleteAsync(delete, _ada, _foreign, "enhanced"));
        Assert.Null(await _world.DeleteAsync(delete, _ada, _mine, "enhanced"));
        Assert.Equal((null, "foreign"), ((object?)_d.Find("smp_case", _mine), _d.Find("smp_case", _foreign)!["smp_title"]));
    }

    /// <summary>
    /// As measured: the filter of the Create privilege says nothing, and Dataverse refuses a new row that the Read filter does not select.
    /// </summary>
    [Fact]
    public async Task A_new_row_must_be_one_that_the_contact_can_read()
    {
        Own();
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"],
            lookups: [Ask.Link("smp_accountid", "account", Rule.SignedIn())], changesAccess: ["smp_accountid"]);
        _site.Permission("companies", "account", Scope.Global, Rights.All, [_role]);
        async Task<bool> CreatesAsync(Guid account) =>
            (await _world.CreateAsync(rules, _ada, new { smp_title = "new", smp_accountid = account }, "enhanced")).Refusal is null;
        Assert.True(await CreatesAsync(_north));
        Assert.False(await CreatesAsync(_south));

        // Read is gone on the portal and Create is still there.
        _site.Lagging = true;
        _site.SetPrivilege(_role, Rights.Read, "smp_case", null);
        Forget();
        Assert.False(await CreatesAsync(_north));

        _site.Lagging = false;
        _d.Update("account", _north, new { name = "North again" });
        Forget();
        Assert.True(await CreatesAsync(_north));
        _site.Lagging = true;
        _site.SetPrivilege(_role, Rights.Create, "smp_case", null);
        Forget();
        Assert.False(await CreatesAsync(_north));
    }

    /// <summary>
    /// For a lookup Dataverse asks the user Append on the written row and Append To on the other, as measured. A site that acts as the user leaves
    /// the two other filters to it, as the portal does; where the application asks, it asks all four.
    /// </summary>
    [Theory]
    [InlineData("smp_case", Rights.Append)]
    [InlineData("smp_case", Rights.AppendTo)]
    [InlineData("account", Rights.Append)]
    [InlineData("account", Rights.AppendTo)]
    public async Task A_lookup_needs_both_append_filters_on_both_rows(string table, Rights lost)
    {
        Own();
        _site.Permission("companies", "account", Scope.Global, Rights.All, [_role]);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"],
            lookups: [Ask.Link("smp_accountid", "account", Rule.Baseline())], changesAccess: ["smp_accountid"]);
        async Task<bool> CreatesAsync() => (await _world.CreateAsync(rules, _ada, new { smp_title = "new", smp_accountid = _north }, "enhanced")).Refusal is null;
        Assert.True(await CreatesAsync());

        _site.Lagging = true;
        _site.SetPrivilege(_role, lost, table, null);
        Forget();
        var asked = (table, lost) is ("smp_case", Rights.Append) or ("account", Rights.AppendTo);
        Assert.Equal(Acts && !asked, await CreatesAsync());
    }

    /// <summary>
    /// As measured: the portal creates a note on a row only with Append and Append To on both, the note and the row, though Dataverse asks for less.
    /// </summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("Append on the note", false)]
    [InlineData("Append To on the note", false)]
    [InlineData("Append on the case", false)]
    [InlineData("Append To on the case", false)]
    public async Task A_new_note_needs_both_append_rights_on_the_note_and_on_its_row(string lacks, bool allowed)
    {
        Rights Without(string side) => lacks == $"Append on the {side}" ? Rights.All & ~Rights.Append : lacks == $"Append To on the {side}" ? Rights.All & ~Rights.AppendTo : Rights.All;
        Own(Without("case"));
        _site.Permission("notes", "annotation", Scope.Global, Without("note"), [_role]);
        if (Acts)
        {
            // Dataverse itself would take the note: whatever the records lack, the generated role has here.
            foreach (var table in new[] { "annotation", "smp_case" })
            {
                _site.SetPrivilege(_role, Rights.Append, table, "Global");
                _site.SetPrivilege(_role, Rights.AppendTo, table, "Global");
            }

            // Only now, because a privilege that is set starts from what the records generate.
            _site.Lagging = true;
        }

        var rules = Ask.Rules(
            Rule.Baseline(), Privilege.Create | Privilege.Append, "annotation", TargetKind.Create, writes: ["subject"],
            under: new UnderRule("objectid", "smp_case", _ => _mine));

        var (id, refusal) = await _world.CreateAsync(rules, _ada, new { subject = "note" }, "enhanced", input: new object());

        if (!allowed)
        {
            IsDenied(refusal);
            return;
        }

        Assert.Null(refusal);
        Assert.Equal(Acts ? _user : ApplicationUser, _d.Requests.Writes[_d.Requests.Writes.Count - 1].ActingUser);
        Assert.Equal(_mine, ((Reference)_d.Find("annotation", id!.Value)!["objectid"]!).Id);
    }

    /// <summary>As measured: the portal changes and removes a note with the rights of the note, without any append right on it.</summary>
    [Fact]
    public async Task A_note_is_changed_and_removed_with_its_own_rights()
    {
        Own();
        _site.Permission("notes", "annotation", Scope.Global, Rights.Read | Rights.Write | Rights.Delete, [_role]);
        var note = _d.Add("annotation", new { subject = "note", objectid = new Reference("smp_case", _mine) });

        Assert.Null(await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, "annotation", writes: ["subject"]), _ada, note, new { subject = "changed" }, "enhanced"));
        Assert.Null(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, "annotation"), _ada, note, "enhanced"));
        Assert.Null(_d.Find("annotation", note));
    }

    /// <summary>
    /// As the portal was seen to do: the table permissions must give Append To on the row and Append on the other one, then Dataverse must give the
    /// user of the contact Append on the row and Append To on the other one. So each of the four rights is needed, to make a link and to remove it.
    /// </summary>
    [Theory]
    [InlineData(null, null, "nothing")]
    [InlineData("smp_case", Rights.Append, "both")]
    [InlineData("smp_case", Rights.AppendTo, "both")]
    [InlineData("smp_tag", Rights.Append, "both")]
    [InlineData("smp_tag", Rights.AppendTo, "both")]
    [InlineData("smp_case", Rights.Append, "the stored filter")]
    [InlineData("smp_case", Rights.AppendTo, "the stored filter")]
    [InlineData("smp_tag", Rights.Append, "the stored filter")]
    [InlineData("smp_tag", Rights.AppendTo, "the stored filter")]
    [InlineData("smp_case", Rights.AppendTo, "the permission")]
    [InlineData("smp_tag", Rights.Append, "the permission")]
    public async Task A_many_to_many_link_needs_all_four_rights_to_be_made_and_removed(string? table, Rights? lacks, string saidBy)
    {
        Rights Given(string of) => table == of && saidBy == "both" ? Rights.All & ~lacks!.Value : Rights.All;
        var cases = Own(Given("smp_case"));
        var tags = _site.Permission("tags", "smp_tag", Scope.Global, Given("smp_tag"), [_role]);
        var (free, linked) = (_d.Add("smp_tag", new { smp_name = "pump" }), _d.Add("smp_tag", new { smp_name = "valve" }));
        _d.Link("smp_case_tag", _mine, linked);
        if (saidBy == "the stored filter")
        {
            // The records give the right. The user has the privilege, and the filter that the portal stored reaches no row, so no owner of one helps.
            _site.SetPrivilege(_role, lacks!.Value, table!, "RecordFilter", Guid.CreateVersion7());
            _site.Lagging = true;
        }

        if (saidBy == "the permission")
        {
            // The roles are generated, and then the record of a permission loses the right before the portal generates again.
            Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.Baseline(), site: "enhanced"));
            _site.Lagging = true;
            _site.SetRights(table == "smp_case" ? cases : tags, Rights.All & ~lacks!.Value);
            Forget();
        }

        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Baseline())]);
        foreach (var (unlink, tag) in new[] { (false, free), (true, linked) })
        {
            var before = _d.Requests.Count;

            var refused = await _world.LinkAsync(rules, _ada, _mine, "smp_case_tag", tag, unlink, site: "enhanced");

            var sent = _d.Requests.Operations.Where(request => request.Number > before && request.Address.Contains("$ref", StringComparison.Ordinal)).ToList();
            Assert.All(sent, request => Assert.Equal(Acts ? _user : ApplicationUser, request.ActingUser));
            if (table is null)
            {
                Assert.Null(refused);
                Assert.Equal(204, Assert.Single(sent).Status);
                continue;
            }

            IsDenied(refused);
            // What the table permissions do not give is not even sent, and Dataverse is asked about Append To on the row before the handler runs. The
            // rest is Dataverse's to refuse when it is sent.
            var isDataverses = (table, lacks) is ("smp_case", Rights.Append) or ("smp_tag", Rights.AppendTo) || (saidBy == "the stored filter" && table == "smp_tag");
            // Where the application asks, it asks the stored filters instead, so nothing is sent at all.
            Assert.Equal(Acts && isDataverses ? [403] : [], sent.Select(request => request.Status));
        }

        Assert.Equal(table is null ? [free] : [linked], _d.Rows("smp_case_tag").Select(row => (Guid)row["smp_tagid"]!).Order());
    }

    [Fact]
    public async Task A_link_to_or_from_a_row_of_somebody_else_is_refused()
    {
        Own();
        var also = _d.Add("smp_case", new { smp_title = "also mine", smp_accountid = _north });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_case", "smp_case", Rule.Baseline())]);
        Assert.Null(await _world.LinkAsync(rules, _ada, _mine, "smp_case_case", also, site: "enhanced"));
        var before = _d.Requests.Count;

        foreach (var unlink in new[] { false, true })
        {
            IsDenied(await _world.LinkAsync(rules, _ada, _mine, "smp_case_case", _foreign, unlink, site: "enhanced"));
            IsDenied(await _world.LinkAsync(rules, _ada, _foreign, "smp_case_case", _mine, unlink, site: "enhanced"));
        }

        Assert.DoesNotContain(_d.Requests.Operations, request => request.Number > before && request.Address.Contains("$ref", StringComparison.Ordinal));
    }

    /// <summary>A row that another part of the rule gives is linked by the application, and one that only the permissions give by the user.</summary>
    [Fact]
    public async Task A_link_under_a_mixed_rule_is_made_by_whoever_may_change_the_row()
    {
        Own();
        var tags = _site.Permission("tags", "smp_tag", Scope.Global, Rights.All, [_role]);
        _d.Add("smp_access", new { smp_contactid = _ada, smp_accountid = _south });
        var tag = _d.Add("smp_tag", new { smp_name = "pump" });
        var rules = Ask.Rules(Mixed, Privilege.Write, links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Baseline())]);
        var application = ApplicationUser;
        async Task<List<Guid>> LinkAsync(Guid row, bool unlink, bool allowed)
        {
            var before = _d.Requests.Count;
            var refused = await _world.LinkAsync(rules, _ada, row, "smp_case_tag", tag, unlink, site: "enhanced");
            if (allowed) Assert.Null(refused);
            else IsDenied(refused);
            return [.. _d.Requests.Operations.Where(request => request.Number > before && request.Address.Contains("$ref", StringComparison.Ordinal)).Select(request => request.ActingUser)];
        }

        foreach (var unlink in new[] { false, true })
        {
            Assert.Equal([Acts ? _user : application], await LinkAsync(_mine, unlink, allowed: true));
            Assert.Equal([application], await LinkAsync(_foreign, unlink, allowed: true));
        }

        // The path gives the row, so only the table permissions say what may be at its other end.
        _site.SetRights(tags, Rights.All & ~Rights.Append);
        Forget();
        Assert.Empty(await LinkAsync(_foreign, unlink: false, allowed: false));
        Assert.Empty(await LinkAsync(_mine, unlink: false, allowed: false));
    }

    /// <summary>Column security is Dataverse's to apply to the user of the contact.</summary>
    [Fact]
    public async Task Dataverse_refuses_a_value_for_a_protected_column()
    {
        _site.Permission("vaults", "smp_vault", Scope.Account, Rights.All, [_role], "smp_account_smp_vault");
        var vault = _d.Add("smp_vault", new { smp_name = "north", smp_accountid = _north, smp_code = "1234" });
        var refused = await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, "smp_vault", writes: ["smp_code"]), _ada, vault, new { smp_code = "0000" }, "enhanced");
        IsDenied(refused);
        // Dataverse says it to the user. The application may write the column, so Portaqor says it itself.
        Assert.Contains(Acts ? "0x8004f508" : "column security", refused!.Message, StringComparison.Ordinal);
        Assert.Equal("1234", _d.Find("smp_vault", vault)!["smp_code"]);
    }

    /// <summary>
    /// As measured: the role of a portal kept filters without any condition after the Global permissions were deleted, and the filter alone selected
    /// 84 contacts where the portal answered with 2. Such a filter counts only while the records hold a Global permission.
    /// </summary>
    [Fact]
    public async Task A_stale_filter_without_a_condition_gives_nothing()
    {
        Own(Rights.Read);
        var all = _site.Permission("all", "smp_case", Scope.Global, Rights.Read, [_role]);
        Assert.Equal([_mine, _foreign], (await ListAsync())!);

        _site.Lagging = true;
        _site.SetActive(all, false);
        Forget();
        Assert.DoesNotContain("condition", (string)_d.Find("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"))!["fetchxml"]!, StringComparison.Ordinal);
        // Dataverse would give every row to the user now. The table permissions do not.
        Assert.False(await MayAsync(Privilege.Read, _foreign));
        // Where the application reads the filter itself, one without a condition and without a Global permission refuses the table for the contact.
        if (Acts) Assert.Equal([_mine], (await ListAsync())!);
        else Assert.Null(await ListAsync());
        Assert.Empty((await MixedListAsync())!);
    }

    /// <summary>The filter still holds the part of a permission that is gone, beside the part of one that counts.</summary>
    [Theory]
    [InlineData(Scope.Contact)]
    [InlineData(Scope.Custom)]
    public async Task A_stale_part_of_a_filter_opens_no_row(Scope stays)
    {
        const string urgent = """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="2"/></filter></entity></fetch>""";
        var still = _d.Add("smp_case", new { smp_title = "still", smp_contactid = _ada, smp_priority = 2 });
        var account = Own(Rights.Read);
        if (stays is Scope.Custom) _site.Permission("urgent", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: urgent);
        else _site.Permission("of the contact", "smp_case", Scope.Contact, Rights.Read, [_role], "smp_contact_smp_case");
        Assert.Equal([_mine, still], (await ListAsync())!);

        _site.Lagging = true;
        _site.SetActive(account, false);
        Forget();
        // The portal's filter still selects the row of the account.
        Assert.Contains(_mine, _site.SelectedByStoredFilters(_user, Rights.Read, "smp_case"));
        Assert.False(await MayAsync(Privilege.Read, _mine));
        Assert.Equal([still], (await ListAsync())!);
    }

    [Fact]
    public async Task A_custom_permission_with_a_query_without_a_condition_or_with_an_unknown_part_gives_nothing()
    {
        Own(Rights.Read);
        var custom = _site.Permission("odd", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: """<fetch><entity name="smp_case"/></fetch>""");
        var decision = await ReadAsync();
        Assert.False(decision.IsAllowed);
        Assert.Contains("'odd'", decision.Reason, StringComparison.Ordinal);
        Assert.Null(await ListAsync());
        _site.SetActive(custom, false);
        _site.Permission("teams", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq-userteams"/></filter></entity></fetch>""");
        Forget();
        Assert.False(await MayAsync(Privilege.Read, _mine));
    }

    /// <summary>The contact may write every case and read those of the account: the changed row must still be one that the contact can read.</summary>
    [Fact]
    public async Task A_change_that_moves_a_row_out_of_reach_is_refused_and_so_is_a_new_row_there()
    {
        Own(Rights.Read | Rights.Append | Rights.AppendTo);
        _site.Permission("all", "smp_case", Scope.Global, Rights.Write | Rights.Create | Rights.Append | Rights.AppendTo, [_role]);
        _site.Permission("companies", "account", Scope.Global, Rights.All, [_role]);
        var lookups = new[] { Ask.Link("smp_accountid", "account", Rule.SignedIn()) };
        var update = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_accountid", "smp_title"], lookups: lookups, changesAccess: ["smp_accountid"]);
        IsDenied(await _world.UpdateAsync(update, _ada, _mine, new { smp_accountid = new RowReference("account", _south) }, "enhanced"));
        IsDenied(await _world.UpdateAsync(update, _ada, _foreign, new { smp_title = "out of reach" }, "enhanced"));
        Assert.Equal(_north, ((Reference)_d.Find("smp_case", _mine)!["smp_accountid"]!).Id);
        Assert.Null(await _world.UpdateAsync(update, _ada, _mine, new { smp_title = "within" }, "enhanced"));

        var create = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: lookups, changesAccess: ["smp_accountid"]);
        Assert.NotNull((await _world.CreateAsync(create, _ada, new { smp_title = "new", smp_accountid = _south }, "enhanced")).Refusal);
        Assert.Null((await _world.CreateAsync(create, _ada, new { smp_title = "new", smp_accountid = _north }, "enhanced")).Refusal);
    }

    /// <summary>Here no lookup is declared: Portaqor fills the one of the permission, which is a lookup like any other.</summary>
    [Theory]
    [InlineData(Rights.Append)]
    [InlineData(Rights.AppendTo)]
    public async Task A_new_row_with_a_lookup_needs_both_append_filters_of_its_own_table(Rights lost)
    {
        Own();
        _site.Permission("companies", "account", Scope.Global, Rights.All, [_role]);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], changesAccess: ["smp_accountid"]);
        async Task<bool> CreatesAsync() => (await _world.CreateAsync(rules, _ada, new { smp_title = "new" }, "enhanced")).Refusal is null;
        Assert.True(await CreatesAsync());

        _site.Lagging = true;
        _site.SetPrivilege(_role, lost, "smp_case", null);
        Forget();
        // Dataverse asks the user Append on the written table and no Append To there.
        Assert.Equal(Acts && lost is Rights.AppendTo, await CreatesAsync());
    }

    /// <summary>
    /// As measured: the portal lets every contact read the own account without a table permission. Portaqor asks for one, so it is narrower there.
    /// </summary>
    [Fact]
    public async Task What_the_portal_gives_without_a_table_permission_is_not_given()
    {
        Assert.Contains(_north, _site.SelectedByStoredFilters(_user, Rights.Read, "account"));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _north, table: "account", site: "enhanced"));

        _site.Permission("own account", "account", Scope.Contact, Rights.Read, [_role], "contact_customer_accounts");
        Forget();
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _north, table: "account", site: "enhanced"));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _south, table: "account", site: "enhanced"));
    }

    [Fact]
    public async Task Activity_tables_share_their_privileges_and_each_gets_the_part_of_the_filter_that_is_about_it()
    {
        var task = _d.Add("task", new { subject = "north", regardingobjectid = new Reference("account", _north) });
        var other = _d.Add("task", new { subject = "south", regardingobjectid = new Reference("account", _south) });
        var email = _d.Add("email", new { subject = "north", regardingobjectid = new Reference("account", _north) });
        _site.Permission("tasks", "task", Scope.Account, Rights.Read, [_role], "Account_Tasks");
        Assert.Equal([task], _site.SelectedByStoredFilters(_user, Rights.Read, "task"));

        Assert.True(await _world.MayAsync(Privilege.Read, _ada, task, table: "task", site: "enhanced"));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, other, table: "task", site: "enhanced"));
        // The same privilege, and nothing of the filter is about emails.
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, email, table: "email", site: "enhanced"));

        _site.Permission("mails", "email", Scope.Account, Rights.Read, [_role], "Account_Emails");
        Forget();
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, email, table: "email", site: "enhanced"));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, task, table: "task", site: "enhanced"));
    }

    [Fact]
    public async Task The_names_of_the_privileges_come_from_the_metadata()
    {
        var purchase = _d.Add("smp_purchase", new { smp_name = "pump", smp_accountid = _north });
        _d.Add("smp_unnamed", new { smp_name = "pump", smp_accountid = _north });
        _site.Permission("purchases", "smp_purchase", Scope.Account, Rights.Read, [_role], "smp_account_smp_purchase");
        _site.Permission("unnamed", "smp_unnamed", Scope.Account, Rights.Read, [_role], "smp_account_smp_unnamed");

        Assert.True(await _world.MayAsync(Privilege.Read, _ada, purchase, table: "smp_purchase", site: "enhanced"));
        // A list that is asked as the application gets no row of it from the baseline, because Portaqor cannot tell which privilege counts.
        var other = _d.Add("smp_unnamed", new { smp_name = "valve" });
        _evaluator.Gives(AccessAnswer.AllowOnly(other));
        var rule = Rule.Any(Rule.Baseline(), Rule.Custom<Evaluator>());
        Assert.Equal([other], (await _world.ListAsync(_ada, rule, "smp_unnamed", "enhanced"))!);
    }

    /// <summary>The portal is behind the permissions, or lost a privilege: both the records and the generated filter must allow.</summary>
    [Theory]
    [InlineData("permission switched off")]
    [InlineData("role removed from the contact")]
    [InlineData("permission not generated yet")]
    [InlineData("filter narrower than the permissions")]
    public async Task A_row_needs_the_table_permissions_and_the_generated_filter(string lag)
    {
        var own = Own();
        Assert.True(await MayAsync(Privilege.Read, _mine));
        _site.Lagging = true;
        var row = _mine;
        switch (lag)
        {
            case "permission switched off": _site.SetActive(own, false); break;
            case "role removed from the contact": _site.Unassign(_ada, _role); break;
            case "permission not generated yet":
                _site.Permission("all", "smp_case", Scope.Global, Rights.Read, [_role]);
                row = _foreign;
                break;
            case "filter narrower than the permissions":
                _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new
                {
                    fetchxml = """<fetch mapping="logical"><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="2"/></filter></entity></fetch>""",
                });
                break;
        }

        Forget();
        Assert.False(await MayAsync(Privilege.Read, row));
        Assert.DoesNotContain(row, await ListAsync() ?? []);
    }

    [Fact]
    public async Task A_missing_read_right_cannot_hide_an_unreadable_write_filter_from_advice()
    {
        Own(Rights.Write);
        _site.SetPrivilege(_role, Rights.Write, "smp_case", "RecordFilter", Guid.CreateVersion7());
        _evaluator.Gives(AccessAnswer.Allow());
        var rule = Rule.Advised<Evaluator>(Rule.Baseline());
        var rules = Ask.Rules(rule, Privilege.Read | Privilege.Write, writes: ["smp_title"]);
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_title = "changed" }, "enhanced"));
        Assert.Empty(_evaluator.Asked);
        Assert.Empty(_d.Requests.Writes);

        _site.SetPrivilege(_role, Rights.Write, "smp_case", "RecordFilter", _site.RecordFilterOf(_role, Rights.Write, "smp_case"));
        Forget();
        Assert.True((await _world.DecideAsync(rules, _ada, _mine, "enhanced")).IsAllowed);
        var advice = Assert.Single(_evaluator.Asked).Advice!;
        Assert.Equal(AdviceOutcome.InsufficientRights, advice.Outcome);
        Assert.Equal(Privilege.Read, advice.MissingPrivilege);
    }

    [Fact]
    public async Task An_unreadable_filter_cannot_be_treated_as_a_missing_right()
    {
        Own();
        _site.SetPrivilege(_role, Rights.Read, "smp_case", "RecordFilter", Guid.CreateVersion7());
        _evaluator.Gives(AccessAnswer.Allow());
        var rule = Rule.Advised<Evaluator>(Rule.Baseline());
        Assert.False(await MayAsync(Privilege.Read, _mine, rule));
        _d.Add("smp_access", new { smp_contactid = _ada, smp_accountid = _south });
        Assert.Null(await ListAsync(Rule.Any(rule, Rule.Path("granted"))));
        Assert.Null(await ListAsync(Rule.Any(Rule.Path("granted"), rule)));
        Assert.Empty(_evaluator.Asked);
    }

    [Fact]
    public async Task A_filter_that_the_portal_replaces_counts_within_a_minute()
    {
        Own();
        Assert.Equal([_mine], (await MixedListAsync())!);
        _site.Lagging = true;
        _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new
        {
            fetchxml = """<fetch mapping="logical"><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="2"/></filter></entity></fetch>""",
        });
        // Dataverse applies it at once to its user. Portaqor's copy of it, which the application needs, lives for a minute.
        Assert.Equal(Acts ? [] : [_mine], (await ListAsync())!);
        Assert.Equal([_mine], (await MixedListAsync())!);

        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty((await MixedListAsync())!);
    }

    [Fact]
    public async Task A_privilege_that_the_portal_took_away_refuses_a_list_and_does_not_empty_it()
    {
        Own();
        Assert.True(await MayAsync(Privilege.Read, _mine));
        _site.Lagging = true;
        _site.SetPrivilege(_role, Rights.Read, "smp_case", null);
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.False(await MayAsync(Privilege.Read, _mine));
        // A list is refused too, by Dataverse or by what Portaqor reads of the roles.
        if (Acts) Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => ListAsync())).Code);
        else Assert.Null(await ListAsync());
        // In a mixed list the baseline gives nothing, by what Portaqor reads of the roles.
        Assert.Empty((await MixedListAsync())!);
    }

    [Theory]
    [InlineData("Global", false, false)]
    [InlineData("Global", false, true, true)]
    [InlineData("Deep", false, false)]
    [InlineData("Basic", false, false)]
    [InlineData("RecordFilter", false, false)]
    [InlineData("RecordFilter", true, false)]
    public async Task Only_the_depths_that_Power_Pages_uses_count_and_a_filter_must_exist(string depth, bool namesAMissingFilter, bool allowed, bool globalPermission = false)
    {
        Own();
        if (globalPermission) _site.Permission("all", "smp_case", Scope.Global, Rights.Read, [_role]);
        _d.Add("smp_case", new { smp_title = "second", smp_accountid = _north });
        Assert.Contains(_mine, (await MixedListAsync())!);
        _site.Lagging = true;
        _site.SetPrivilege(_role, Rights.Read, "smp_case", depth, namesAMissingFilter ? Guid.CreateVersion7() : null);
        Forget();
        var found = await MixedListAsync() ?? [];
        Assert.Equal(allowed, found.Contains(_mine));
        // Every row for the portal is still not more than the permissions of the records give.
        Assert.Equal(globalPermission, found.Contains(_foreign));
    }

    [Theory]
    [InlineData("""<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="ne" value="2"/></filter></entity></fetch>""")]
    [InlineData("""<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq-userteams"/></filter></entity></fetch>""")]
    [InlineData("""<fetch><entity name="smp_case"><filter><condition attribute="smp_secret" operator="not-null"/></filter></entity></fetch>""")]
    [InlineData("""<fetch><entity name="smp_case"><filter type="or"/></entity></fetch>""")]
    [InlineData("""<fetch><entity name="account"/></fetch>""")]
    [InlineData("""<!DOCTYPE fetch [<!ENTITY a "smp_case">]><fetch><entity name="&a;"/></fetch>""")]
    public async Task One_unreadable_part_refuses_the_whole_filter(string fetchXml)
    {
        Own();
        Assert.Equal([_mine], (await MixedListAsync())!);
        _site.Lagging = true;
        _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new { fetchxml = fetchXml });
        Forget();
        var decision = await MixedAsync();
        Assert.False(decision.IsAllowed);
        Assert.Contains("is not understood", decision.Reason, StringComparison.Ordinal);
    }

    /// <summary>Dataverse applies the stored filter itself, so what Portaqor cannot read of it matters only where Portaqor has to apply it.</summary>
    [Fact]
    public async Task An_unknown_filter_form_refuses_a_mixed_list_only()
    {
        Own();
        Assert.Equal([_mine], (await MixedListAsync())!);
        _site.Lagging = true;
        _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new
        {
            fetchxml = """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="ne" value="2"/></filter></entity></fetch>""",
        });
        Forget();
        // As the user, Dataverse applies the filter. The application has to read it itself, so there it refuses everything.
        Assert.Equal(Acts, await MayAsync(Privilege.Read, _mine));
        if (Acts) Assert.Equal([_mine], (await ListAsync())!);
        else Assert.Null(await ListAsync());
        Assert.Null(await MixedListAsync());
    }

    /// <summary>A second role with a filter that cannot be read: the rows of the first one alone would cut lists without anybody seeing it.</summary>
    [Fact]
    public async Task One_unreadable_filter_of_several_roles_refuses_all()
    {
        Own();
        var other = _site.Role("Reader");
        _site.Assign(_ada, other);
        _site.Permission("all", "smp_case", Scope.Global, Rights.Read, [other]);
        Assert.Equal([_mine, _foreign], (await MixedListAsync())!);

        _site.Lagging = true;
        _d.Update("recordfilter", _site.RecordFilterOf(other, Rights.Read, "smp_case"), new { fetchxml = "<fetch/>" });
        Forget();
        Assert.Null(await MixedListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_web_role_needs_the_security_role_that_it_names(bool hasIt)
    {
        Own();
        if (!hasIt) _d.Update("powerpagecomponent", _role, new { content = """{"authenticatedusersrole":false}""" });
        Assert.Equal(hasIt, (await MixedListAsync())?.Contains(_mine) is true);
        Assert.Equal(!hasIt, _world.Get<Notices>().Current.Concat(_world.Get<Notices>().Unused).Any(notice => notice.Text.Contains("names no security role", StringComparison.Ordinal)));
    }

    /// <summary>A role that the mapped user holds but that no counting web role names gives nothing.</summary>
    [Fact]
    public async Task Only_the_security_roles_of_the_counting_web_roles_count()
    {
        Own();
        var other = _site.Role("Other");
        _site.Permission("all", "smp_case", Scope.Global, Rights.Read, [other]);
        Assert.True(await MayAsync(Privilege.Read, _mine));
        // The user still holds the role of a web role that the contact does not have, as after a removal that the portal has not done yet.
        _site.Lagging = true;
        _d.Link("systemuserroles_association", _user, _site.SecurityRoleOf(other));
        _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new { fetchxml = """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="7"/></filter></entity></fetch>""" });
        Forget();
        Assert.DoesNotContain(_mine, await MixedListAsync() ?? []);
    }

    [Fact]
    public async Task A_custom_permission_is_decided_by_its_stored_filter()
    {
        const string urgent = """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="2"/></filter></entity></fetch>""";
        var high = _d.Add("smp_case", new { smp_title = "high", smp_priority = 2 });
        _site.Permission("urgent", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: urgent);
        Assert.False(await MayAsync(Privilege.Read, _mine));
        Assert.Equal([high], (await ListAsync())!);
    }

    [Fact]
    public async Task A_custom_permission_that_joins_other_tables_refuses_its_table()
    {
        const string joined = """<fetch><entity name="smp_case"><link-entity name="account" from="accountid" to="smp_accountid"><filter><condition attribute="name" operator="eq" value="North"/></filter></link-entity></entity></fetch>""";
        Own();
        _site.Permission("of North", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: joined);
        var refused = await ReadAsync();
        Assert.False(refused.IsAllowed);
        Assert.Contains("'of North'", refused.Reason, StringComparison.Ordinal);
        Assert.Null(await ListAsync());
        Assert.Contains(_world.Get<Notices>().Unused, notice => notice.Source == "permissions/enhanced" && notice.Text.Contains("'of North'", StringComparison.Ordinal));
    }

    /// <summary>The portal leaves the join out and applies the rest of the query, so the column that the rest compares decides about access there.</summary>
    [Fact]
    public async Task A_column_of_a_custom_query_with_a_join_decides_about_access()
    {
        const string joined = """<fetch><entity name="smp_case"><filter><condition attribute="smp_priority" operator="eq" value="2"/></filter><link-entity name="account" from="accountid" to="smp_accountid"/></entity></fetch>""";
        _site.Permission("urgent of an account", "smp_case", Scope.Custom, Rights.Read, [_role], fetchXml: joined);
        var (id, refusal) = await _world.CreateAsync(Ask.Rules(Rule.SignedIn(), Privilege.Create, target: TargetKind.Create, writes: ["smp_priority"]), _ada, new { smp_priority = 2 });
        Assert.Null(id);
        Assert.Contains("decides about access", refusal?.Message, StringComparison.Ordinal);
    }

    /// <summary>As on the portal: the user of the contact gets the row without the protected column, and cannot ask for rows by its value.</summary>
    [Fact]
    public async Task A_protected_column_stays_empty_and_cannot_be_asked_for()
    {
        _site.Permission("vaults", "smp_vault", Scope.Account, Rights.Read, [_role], "smp_account_smp_vault");
        const string Code = "private-vault-1234";
        var vault = _d.Add("smp_vault", new { smp_name = "north", smp_accountid = _north, smp_code = Code });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Read, "smp_vault", TargetKind.List, reads: ["smp_name", "smp_code"]);
        var call = _world.Call(null, _ada, null, "enhanced");
        var decision = await _world.DecideAsync(rules, call);
        if (!Acts)
        {
            // The application would see the column, so a registration that names it is refused.
            Assert.False(decision.IsAllowed);
            Assert.Contains("column security", decision.Reason, StringComparison.Ordinal);
            return;
        }

        Assert.True(decision.IsAllowed, decision.ToString());

        var connection = _world.Get<Portaqor.Tether.IDataverseConnection>();
        var all = FetchQuery.From("smp_vault").Select("smp_name", "smp_code");
        var row = Assert.Single((await connection.QueryAsync(call, decision.Access!, rules, all, new PageRequest(), AccessWorld.Token)).Items);
        Assert.Equal(vault, row.Id);
        Assert.Null(row.Get<string>("smp_code"));
        Assert.DoesNotContain(Code, row.ToString()!, StringComparison.Ordinal);
        Assert.DoesNotContain(Code, System.Text.Json.JsonSerializer.Serialize(row), StringComparison.Ordinal);
        var asked = all.Where("smp_code", Comparison.Equal, Code);
        Assert.Empty((await connection.QueryAsync(call, decision.Access!, rules, asked, new PageRequest(), AccessWorld.Token)).Items);

        // One row is decided as the user too. Of a rule with a second way only the way of the user stays.
        var one = Ask.Rules(Rule.Baseline(), Privilege.Read, "smp_vault", reads: ["smp_code"]);
        Assert.True((await _world.DecideAsync(one, _ada, vault, site: "enhanced")).IsAllowed);
        var either = Ask.Rules(Rule.Any(Rule.Baseline(), Rule.Custom<Evaluator>()), Privilege.Read, "smp_vault", reads: ["smp_code"]);
        _evaluator.Gives(AccessAnswer.Allow());
        Assert.True((await _world.DecideAsync(either, _ada, vault, site: "enhanced")).IsAllowed);
        Assert.False((await _world.DecideAsync(either, _world.Contact(_south, "enhanced", _role), vault, site: "enhanced")).IsAllowed);

        // A mixed list is asked as the application, which Dataverse would give the column.
        _evaluator.Gives(AccessAnswer.AllowOnly(Guid.CreateVersion7()));
        var mixed = await _world.DecideAsync(Ask.Rules(Rule.Any(Rule.Baseline(), Rule.Custom<Evaluator>()), Privilege.Read, "smp_vault", TargetKind.List, reads: ["smp_code"]), _ada, site: "enhanced");
        Assert.False(mixed.IsAllowed);
        Assert.Contains("column security", mixed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task All_with_an_access_path_adds_its_rows_to_the_query()
    {
        Own();
        _d.Add("smp_access", new { smp_contactid = _ada, smp_accountid = _south });
        var both = Rule.All(Rule.Baseline(), Rule.Path("granted"));
        // Each of the two rows is allowed by one part only.
        Assert.True(await MayAsync(Privilege.Read, _mine));
        Assert.True(await MayAsync(Privilege.Read, _foreign, Rule.Path("granted")));
        Assert.False(await MayAsync(Privilege.Read, _mine, both));
        Assert.False(await MayAsync(Privilege.Read, _foreign, both));
        Assert.Empty((await ListAsync(both))!);

        _d.Add("smp_access", new { smp_contactid = _ada, smp_accountid = _north });
        Forget();
        Assert.Equal([_mine], (await ListAsync(both))!);
        Assert.True(await MayAsync(Privilege.Read, _mine, both));
    }

    /// <summary>One user asks, so a list can take the rows of either rule, and a write can use the other rule.</summary>
    [Fact]
    public async Task Any_gives_the_rows_of_both_rules_and_writes_with_either()
    {
        Own();
        _d.Add("smp_access", new { smp_contactid = _ada, smp_accountid = _south });
        var any = Rule.Any(Rule.Baseline(), Rule.Path("granted"));
        Assert.Equal([_mine, _foreign], (await ListAsync(any))!);

        var rules = Ask.Rules(any, Privilege.Write, writes: ["smp_title"]);
        Assert.Null(await _world.UpdateAsync(rules, _ada, _foreign, new { smp_title = "by the path" }, "enhanced"));
        Assert.Equal("by the path", _d.Find("smp_case", _foreign)!["smp_title"]);
    }

    /// <summary>The same contact, the same tables: each site follows its own model.</summary>
    [Fact]
    public async Task Sites_of_both_models_work_side_by_side()
    {
        Own(Rights.Read);
        var classic = _world.Sites["classic"];
        var role = classic.Role("Agent");
        classic.Assign(_ada, role);
        classic.Permission("all", "smp_case", Scope.Global, Rights.Read, [role]);
        Assert.Equal([_mine], (await ListAsync())!);
        Assert.Equal([_mine, _foreign], (await _world.ListAsync(_ada, site: "classic"))!);
        // A failure of the mapped users concerns only the site that needs them.
        Forget();
        _d.Faults.On("powerpagesusermapping", Fault.Error(403, "0x80040220", "missing privilege"));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _foreign, site: "classic"));
        Assert.False(await MayAsync(Privilege.Read, _mine));
        _d.Faults.Clear();
    }

    [Fact]
    public async Task Without_the_privilege_for_record_filters_the_start_warns_and_mixed_lists_are_refused()
    {
        Own();
        _d.Role("Portaqor").Revoke("prvReadRecordFilter").Revoke(Rights.Read, "recordfilter");
        var report = await _world.CheckAsync();
        Assert.Contains(report.Warnings, warning => warning.Contains("record filters", StringComparison.Ordinal));
        Assert.Null(await MixedListAsync());
        Assert.Equal(Acts, await MayAsync(Privilege.Read, _mine));
    }
}

/// <summary>The same with <c>ActAs: PortalUser</c>.</summary>
public sealed class EnhancedAsUserTests : EnhancedTests
{
    protected override string? ActAs => "PortalUser";
}
