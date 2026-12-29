using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Tether;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Updates, new rows, deletes and links: the row before and after, and both ends of every link.</summary>
public sealed class WriteTests : IAsyncLifetime
{
    private static readonly Rule Anybody = Rule.SignedIn();
    private readonly Evaluator _evaluator = new();
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private PowerPagesSite _site = null!;
    private Guid _role, _north, _south, _ada, _mine, _foreign;

    private static CancellationToken Token => AccessWorld.Token;

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(
            p => p.StampOriginator("smp_task", onCreate: "smp_contactid"), settings: PathTests.Settings("company", "read create write append appendTo", "account via parentcustomerid", "smp_case via smp_accountid"),
            services: services => services.AddSingleton(_evaluator));
        (_d, _site) = (_world.Dataverse, _world.Site);
        _role = _site.Role("Agent");
        _north = _d.Add("account", new { name = "North" });
        _south = _d.Add("account", new { name = "South" });
        _ada = _world.Contact(_north, null, _role);
        _mine = _d.Add("smp_case", new { smp_title = "mine", smp_accountid = _north });
        _foreign = _d.Add("smp_case", new { smp_title = "foreign", smp_accountid = _south });
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private void Permission(string table, Scope scope, Rights rights, string? relationship = null, Guid? parent = null) =>
        _site.Permission($"{scope} {table}", table, scope, rights, [_role], relationship, parent);

    private object? Stored(Guid id, string column, string table = "smp_case") => _d.Find(table, id)![column];

    private static void IsDenied(PortaqorException? refusal) => Assert.Equal(ErrorCode.Denied, refusal?.Code);

    // ------------------------------------------------------------------------------------------------ updates

    /// <summary>
    /// A permission for every row lets the contact create, but without Append on the new row no lookup can be set on it. Another permission gives
    /// that for the contact's own rows, so Portaqor fills the lookup that makes the row the contact's own, however the site acts.
    /// </summary>
    [Theory]
    [InlineData(null, "case")]
    [InlineData("PortalUser", "case")]
    [InlineData(null, "task")]
    [InlineData("PortalUser", "task")]
    public async Task A_lookup_that_a_permission_needs_is_filled_beside_a_wider_permission(string? actAs, string kind)
    {
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: actAs)]);
        var (d, site) = (world.Dataverse, world.Sites["enhanced"]);
        var role = site.Role("Agent");
        var account = d.Add("account", new { name = "North" });
        var ada = world.Contact(account, "enhanced", role);
        site.MapUser(ada);
        var table = $"smp_{kind}";
        site.Permission("wide", table, Scope.Global, Rights.Read | Rights.Create | Rights.AppendTo, [role]);
        site.Permission("own", table, Scope.Contact, Rights.Create | Rights.Append, [role], $"smp_contact_smp_{kind}");
        site.Permission("self", "contact", Scope.Self, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        site.Permission("accounts", "account", Scope.Global, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        if (kind == "task") site.Permission("cases", "smp_case", Scope.Global, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        var parent = d.Add("smp_case", new { smp_title = "parent", smp_accountid = account });
        var (rules, values) = kind == "case"
            ? (Ask.Rules(Rule.Baseline(), Privilege.Create, table, TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Rule.Baseline())], changesAccess: ["smp_accountid"]),
                (object)new { smp_title = "new", smp_accountid = account })
            : (Ask.Rules(Rule.Baseline(), Privilege.Create, table, TargetKind.Create, writes: ["smp_name"], under: new UnderRule("smp_caseid", "smp_case", _ => parent)),
                new { smp_name = "new" });

        var (id, refusal) = await world.CreateAsync(rules, ada, values, "enhanced", input: new object());

        Assert.Null(refusal?.Message);
        Assert.Equal(ada, ((Portaqor.Testing.Reference)d.Find(table, id!.Value)!["smp_contactid"]!).Id);
    }

    [Fact]
    public async Task A_row_of_another_account_cannot_be_read_changed_or_deleted()
    {
        Permission("smp_case", Scope.Account, Rights.All, "smp_account_smp_case");
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _foreign));
        IsDenied(await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _foreign, new { smp_title = "taken" }));
        IsDenied(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true), _ada, _foreign));
        Assert.Equal("foreign", Stored(_foreign, "smp_title"));

        Assert.Null(await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _mine, new { smp_title = "changed" }));
        Assert.Equal("changed", Stored(_mine, "smp_title"));
        Assert.Null(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true), _ada, _mine));
        Assert.Null(_d.Find("smp_case", _mine));
    }

    /// <summary>The account lookup decides who may see the case. Moving it out and moving a foreign one in are both refused.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_row_cannot_be_moved_out_of_or_into_the_rights_of_the_contact(bool withPath)
    {
        if (!withPath) Permission("smp_case", Scope.Account, Rights.All, "smp_account_smp_case");
        var rules = Ask.Rules(withPath ? Rule.Path("company") : Rule.Baseline(), Privilege.Write, lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]);

        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_accountid = _south }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_accountid = (Guid?)null }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _foreign, new { smp_accountid = _north }));
        Assert.Equal((new Reference("account", _north), new Reference("account", _south)), (Stored(_mine, "smp_accountid"), Stored(_foreign, "smp_accountid")));

        // The same value is no change, and a rule that allows both sides allows the move.
        Assert.Null(await _world.UpdateAsync(rules, _ada, _mine, new { smp_accountid = _north }));
        Assert.Null(await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]), _ada, _mine, new { smp_accountid = _south }));
        Assert.Equal(new Reference("account", _south), Stored(_mine, "smp_accountid"));
    }

    [Fact]
    public async Task A_column_that_decides_about_access_needs_a_declaration_of_its_own()
    {
        Permission("smp_case", Scope.Account, Rights.All, "smp_account_smp_case");
        LinkRule[] lookups = [Ask.Link("smp_accountid", "account", Anybody)];
        // The administrator added the permission after the start, so the call finds it.
        IsDenied(await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, lookups: lookups), _ada, _mine, new { smp_accountid = _south }));
        IsDenied((await _world.CreateAsync(Ask.Rules(Anybody, Privilege.Create, target: TargetKind.Create, lookups: lookups), _ada, new { smp_accountid = _north })).Refusal);
        Assert.Contains("smp_accountid", _world.Logs.ToString(), StringComparison.Ordinal);

        Assert.Null(await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, lookups: lookups, changesAccess: ["smp_accountid"]), _ada, _mine, new { smp_accountid = _south }));
        // Columns of the contact and the owner decide without any permission.
        IsDenied(await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, "contact", writes: ["emailaddress1"]), _ada, _ada, new { emailaddress1 = "new@example.com" }));
        IsDenied(await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, "contact", lookups: [Ask.Link("parentcustomerid", "account", Anybody)]), _ada, _ada, new { parentcustomerid = _south }));
    }

    /// <summary>The portal shows the text of a note as HTML to whoever may read the note, so a checked write cannot put markup there.</summary>
    [Theory]
    [InlineData("<img src=x onerror=alert(1)>", true)]
    [InlineData("see </p>", true)]
    [InlineData("<!-- hidden -->", true)]
    [InlineData("<?xml?>", true)]
    [InlineData("*WEB* 3 < 4 and a<-b, <<, <", false)]
    public async Task Note_text_with_markup_is_refused(string text, bool refused)
    {
        var create = Ask.Rules(Anybody, Privilege.Create, "annotation", TargetKind.Create, writes: ["notetext"]);
        var (id, refusal) = await _world.CreateAsync(create, _ada, new { notetext = text });
        Assert.Equal(refused ? ErrorCode.Invalid : null, refusal?.Code);

        var note = _d.Add("annotation", new { notetext = "plain" });
        var change = await _world.UpdateAsync(Ask.Rules(Anybody, Privilege.Write, "annotation", writes: ["notetext"]), _ada, note, new { notetext = text });
        Assert.Equal(refused ? ErrorCode.Invalid : null, change?.Code);
        Assert.Equal(refused ? "plain" : text, Stored(note, "notetext", "annotation"));
        Assert.Equal(refused, id is null);
    }

    /// <summary>A row is never visible without its lookups: they go to Dataverse in the request that creates it.</summary>
    [Fact]
    public async Task A_new_row_and_its_lookups_are_one_write()
    {
        var rules = Ask.Rules(Anybody, Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]);
        var before = _d.Requests.Count;

        Assert.Null((await _world.CreateAsync(rules, _ada, new { smp_title = "new", smp_accountid = _north })).Refusal);

        var write = Assert.Single(_d.Requests.Operations, request => request.Number > before && request.Table == "smp_case" && request.Method != "GET");
        Assert.Equal("POST", write.Method);
        Assert.Contains(_north.ToString("D"), write.Body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whoever may only change rows does not get their columns back.</summary>
    [Fact]
    public async Task Reading_columns_needs_Read_also_when_the_operation_names_only_Write()
    {
        Permission("smp_case", Scope.Account, Rights.Write, "smp_account_smp_case");
        Assert.True((await _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _mine)).IsAllowed);
        var decision = await _world.DecideAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, reads: ["smp_note"], writes: ["smp_title"]), _ada, _mine);
        Assert.False(decision.IsAllowed);
        Assert.Contains("Read", decision.Reason, StringComparison.Ordinal);
    }

    /// <summary>Between the decision and the write somebody else changes the row.</summary>
    [Fact]
    public async Task A_change_between_check_and_write_is_a_conflict_and_a_lost_right_is_noticed()
    {
        Permission("smp_case", Scope.Account, Rights.Read | Rights.Write, "smp_account_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        var dataverse = _world.Get<IDataverseConnection>();
        var values = RowValues.From(new { smp_title = "too late" });

        // After the check: the row version does not fit.
        var call = _world.Call(null, _ada);
        await _world.DecideAsync(rules, call, _mine);
        var update = await _world.Access.CheckUpdateAsync(call, rules, call.Row!, values, Token);
        _d.Update("smp_case", _mine, new { smp_note = "somebody else" });
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => dataverse.UpdateAsync(call, update, Token))).Code);
        Assert.Equal("mine", Stored(_mine, "smp_title"));

        // The same when the row was moved away before the write.
        call = _world.Call(null, _ada);
        await _world.DecideAsync(rules, call, _mine);
        update = await _world.Access.CheckUpdateAsync(call, rules, call.Row!, values, Token);
        _d.Update("smp_case", _mine, new { smp_accountid = _south });
        await Assert.ThrowsAsync<PortaqorException>(() => dataverse.UpdateAsync(call, update, Token));
        Assert.Equal("mine", Stored(_mine, "smp_title"));
    }

    /// <summary>The new contact would make the row allowed again, so the rights before the change must count on their own.</summary>
    [Fact]
    public async Task A_row_that_was_lost_since_the_decision_cannot_be_taken_back()
    {
        Permission("smp_case", Scope.Account, Rights.All, "smp_account_smp_case");
        Permission("smp_case", Scope.Contact, Rights.All, "smp_contact_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, lookups: [Ask.Link("smp_contactid", "contact", Anybody)], changesAccess: ["smp_contactid"]);
        var values = RowValues.From(new { smp_contactid = _ada });
        var call = _world.Call(null, _ada);
        await _world.DecideAsync(rules, call, _mine);
        // Not the row of the decision itself, so it is read again and has a new version.
        await _world.Access.CheckUpdateAsync(call, rules, call.Row! with { }, values, Token);
        _d.Update("smp_case", _mine, new { smp_accountid = _south });
        IsDenied(await Assert.ThrowsAsync<PortaqorException>(() => _world.Access.CheckUpdateAsync(call, rules, call.Row! with { }, values, Token)));
    }

    /// <summary>A row that was read by another call, or that the caller made up, is read again with the rule.</summary>
    [Fact]
    public async Task Only_the_row_of_the_decision_is_believed_and_only_for_a_short_time()
    {
        Permission("smp_case", Scope.Account, Rights.All, "smp_account_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write | Privilege.Delete, writes: ["smp_title"], deletesChildRows: true);
        var values = RowValues.From(new { smp_title = "x" });
        var call = _world.Call(null, _ada);
        await _world.DecideAsync(rules, call, _mine);
        await _world.Access.CheckUpdateAsync(call, rules, call.Row!, values, Token);

        // One request fewer for the row of the decision.
        Assert.Equal(0, await _d.Requests.CountDuringAsync(() => _world.Access.CheckUpdateAsync(call, rules, call.Row!, values, Token)));
        Assert.Equal(0, await _d.Requests.CountDuringAsync(() => _world.Access.CheckDeleteAsync(call, rules, call.Row!, Token)));
        var copy = call.Row! with { };
        Assert.Equal(1, await _d.Requests.CountDuringAsync(() => _world.Access.CheckUpdateAsync(call, rules, copy, values, Token)));

        _d.Update("smp_case", _mine, new { smp_accountid = _south });
        IsDenied(await Assert.ThrowsAsync<PortaqorException>(() => _world.Access.CheckUpdateAsync(call, rules, copy, values, Token)));
        IsDenied(await Assert.ThrowsAsync<PortaqorException>(() => _world.Access.CheckDeleteAsync(call, rules, copy, Token)));
    }

    [Fact]
    public async Task Mistakes_of_a_handler_throw_and_send_nothing()
    {
        Permission("smp_case", Scope.Global, Rights.All);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title", "smp_priority", "smp_visiton"], lookups: [Ask.Link("smp_customerid", "account", Anybody), Ask.Link("smp_customerid", "contact", Anybody)]);
        var call = _world.Call(null, _ada);
        await _world.DecideAsync(rules, call, _mine);
        await _world.Access.CheckUpdateAsync(call, rules, call.Row!, RowValues.From(new { smp_title = "fine" }), Token);
        object[] wrong =
        [
            new { smp_note = "undeclared" }, new { smp_missing = 1 }, new { smp_title = 5 }, new { smp_priority = "text" }, new { smp_customerid = _north }, new { smp_customerid = new RowReference("smp_case", _mine) },
            new { smp_customerid = new RowReference("account", Guid.Empty) }, new Dictionary<string, object?> { ["smp_customerid@odata.bind"] = $"/accounts({_north})" }, new Dictionary<string, object?> { ["_smp_customerid_value"] = _north }, new { smp_caseid = Guid.CreateVersion7() }, new { smp_customerid = "account" }, new { statecode = 1 }, new { ownerid = _ada },
        ];
        Assert.Equal(0, await _d.Requests.CountDuringAsync(async () =>
        {
            foreach (var values in wrong) await Assert.ThrowsAsync<InvalidOperationException>(() => _world.Access.CheckUpdateAsync(call, rules, call.Row!, RowValues.From(values), Token));
            // A privilege that the registration does not name.
            await Assert.ThrowsAsync<InvalidOperationException>(() => _world.Access.CheckDeleteAsync(call, rules, call.Row!, Token));
        }));
    }

    [Fact]
    public async Task An_evaluator_is_asked_again_when_a_column_changes_that_it_decides_by()
    {
        var rules = Ask.Rules(Rule.Custom<Evaluator>("smp_priority"), Privilege.Write, writes: ["smp_priority", "smp_title"], changesAccess: ["smp_priority"]);
        _evaluator.Answer = (question, _) => Task.FromResult(question.Changes?.GetValueOrDefault("smp_priority") is > 5 ? AccessAnswer.Deny("too high") : AccessAnswer.Allow());

        Assert.Null(await _world.UpdateAsync(rules, _ada, _mine, new { smp_priority = 3 }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_priority = 9 }));
        Assert.Equal(3, Stored(_mine, "smp_priority"));
        // Another column does not concern it, so it hears of no changes.
        _evaluator.Asked.Clear();
        Assert.Null(await _world.UpdateAsync(rules, _ada, _mine, new { smp_title = "new" }));
        Assert.All(_evaluator.Asked, question => Assert.Null(question.Changes));
    }

    /// <summary>A lookup to several tables pointed to a contact, and only the account is declared: nobody has checked that row.</summary>
    [Fact]
    public async Task A_stored_link_to_an_undeclared_table_cannot_be_replaced()
    {
        _d.Update("smp_case", _mine, new { smp_customerid = new Reference("contact", _ada) });
        var rules = Ask.Rules(Anybody, Privilege.Write, lookups: [Ask.Link("smp_customerid", "account", Anybody)]);
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_customerid = _north }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_customerid = (Guid?)null }));
        Assert.Null(await _world.UpdateAsync(rules with { Lookups = [.. rules.Lookups, Ask.Link("smp_customerid", "contact", Anybody)] }, _ada, _mine, new { smp_customerid = new RowReference("account", _north) }));
        Assert.Equal(new Reference("account", _north), Stored(_mine, "smp_customerid"));
    }

    /// <summary>The permission looks at the parent case, and the write changes a column of that same table.</summary>
    [Fact]
    public async Task A_write_that_could_change_the_rows_above_itself_is_denied()
    {
        var parent = _site.Permission("own", "smp_case", Scope.Account, Rights.Read | Rights.Write, [_role], "smp_account_smp_case");
        _site.Permission("below", "smp_case", Scope.Parent, Rights.Read | Rights.Write, [], "smp_case_parent", parent);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]);
        // Only its own parent gives the right to this case. Moving it to another account would take that parent away.
        _d.Update("smp_case", _mine, new { smp_parentcaseid = _mine });
        Permission("smp_case", Scope.Global, Rights.AppendTo | Rights.Read);
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_accountid = _south }));

        var child = _d.Add("smp_case", new { smp_title = "child", smp_parentcaseid = _mine, smp_accountid = _south });
        Assert.Null(await _world.UpdateAsync(rules, _ada, child, new { smp_title = "changed" }));
        // This move is harmless, but the stored rows cannot prove it: the parent could be this very row.
        IsDenied(await _world.UpdateAsync(rules, _ada, child, new { smp_accountid = _d.Add("account", new { name = "West" }) }));
    }

    // ------------------------------------------------------------------------------------------------ links

    /// <summary>Append To on the changed row and Append on the linked row, each alone and both, for every way to link.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_link_needs_append_to_on_the_row_and_append_on_the_other(bool appendTo, bool append)
    {
        var region = _d.Add("smp_region", new { smp_name = "Coast" });
        var tag = _d.Add("smp_tag", new { smp_name = "pump" });
        var linked = _d.Add("smp_case", new { smp_title = "linked", smp_regionid = region });
        _d.Link("smp_case_tag", linked, tag);
        Permission("smp_case", Scope.Global, Rights.Read | Rights.Write | Rights.Create | (appendTo ? Rights.AppendTo : 0));
        Permission("smp_region", Scope.Global, append ? Rights.Append | Rights.Read : Rights.Read);
        Permission("smp_tag", Scope.Global, append ? Rights.Append | Rights.Read : Rights.Read);
        var update = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"], lookups: [Ask.Link("smp_regionid", "smp_region", Rule.Baseline())], links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Baseline())]);
        var create = update with { Target = TargetKind.Create, Named = Privilege.Create, Links = [] };

        var allowed = appendTo && append;
        void Check(PortaqorException? refusal)
        {
            if (allowed) Assert.Null(refusal);
            else IsDenied(refusal);
        }

        Check((await _world.CreateAsync(create, _ada, new { smp_title = "new", smp_regionid = region })).Refusal);
        Check(await _world.UpdateAsync(update, _ada, _mine, new { smp_regionid = region }));
        Check(await _world.LinkAsync(update, _ada, _mine, "smp_case_tag", tag));
        // Clearing and unlinking need the pair for the row that was linked before.
        Check(await _world.UpdateAsync(update, _ada, linked, new { smp_regionid = (Guid?)null }));
        Check(await _world.LinkAsync(update, _ada, linked, "smp_case_tag", tag, unlink: true));
        Assert.Equal(allowed ? new Reference("smp_region", region) : null, Stored(_mine, "smp_regionid"));
        Assert.Equal(allowed ? null : new Reference("smp_region", region), Stored(linked, "smp_regionid"));

        // An operation that declares no link does not need the pair.
        Assert.Null(await _world.UpdateAsync(update with { Lookups = [], Links = [] }, _ada, _mine, new { smp_title = "changed" }));
    }

    /// <summary>The right to the new row does not help when the old one belongs to somebody else.</summary>
    [Fact]
    public async Task Changing_a_lookup_needs_the_right_to_both_linked_rows()
    {
        Permission("smp_case", Scope.Global, Rights.Read | Rights.Write | Rights.AppendTo);
        Permission("contact", Scope.Self, Rights.Append);
        var ben = _world.Contact(_south);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, lookups: [Ask.Link("smp_requestedby", "contact", Rule.Baseline())]);

        Assert.Null(await _world.UpdateAsync(rules, _ada, _mine, new { smp_requestedby = _ada }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_requestedby = ben }));
        _d.Update("smp_case", _mine, new { smp_requestedby = ben });
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_requestedby = _ada }));
        IsDenied(await _world.UpdateAsync(rules, _ada, _mine, new { smp_requestedby = (Guid?)null }));
        Assert.Equal(new Reference("contact", ben), Stored(_mine, "smp_requestedby"));
    }

    [Fact]
    public async Task A_link_that_the_input_names_is_checked_before_the_handler_and_cannot_be_exchanged()
    {
        Permission("smp_case", Scope.Global, Rights.Read | Rights.Write | Rights.AppendTo);
        Permission("account", Scope.Account, Rights.Append, "account_parent_account");
        _site.Permission("own account", "account", Scope.Contact, Rights.Append | Rights.Read, [_role], "account_primary_contact");
        _d.Update("account", _north, new { primarycontactid = _ada });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, lookups: [Ask.Link("smp_accountid", "account", Rule.Baseline(), input => ((CaseInput)input).AccountId)]);

        // The rights to a foreign account are missing, so the operation does not even start.
        var decision = await _world.DecideAsync(rules, _ada, _mine, input: new CaseInput(_mine, _south));
        Assert.False(decision.IsAllowed);
        Assert.True((await _world.DecideAsync(rules, _ada, _foreign, input: new CaseInput(_foreign, _north))).IsAllowed);
        // It is linked already: that is no change.
        Assert.True((await _world.DecideAsync(rules, _ada, _foreign, input: new CaseInput(_foreign, _south))).IsAllowed);
        // The handler writes another row than the one that was checked.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _world.UpdateAsync(rules, _ada, _mine, new { smp_accountid = _south }, input: new CaseInput(_mine, _north)));
    }

    [Fact]
    public async Task Only_declared_relationships_between_the_two_tables_can_be_linked()
    {
        Permission("smp_case", Scope.Global, Rights.All);
        Permission("smp_tag", Scope.Global, Rights.All);
        var tag = _d.Add("smp_tag", new { smp_name = "pump" });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Baseline()), Ask.Link("smp_case_contact", "smp_tag", Rule.Baseline())]);
        Assert.Null(await _world.LinkAsync(rules, _ada, _mine, "smp_case_tag", tag));
        IsDenied(await _world.LinkAsync(rules, _ada, _mine, "smp_case_tag", Guid.CreateVersion7()));
        foreach (var name in new[] { "smp_case_contact", "smp_case_case", "smp_account_smp_case" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => _world.LinkAsync(rules, _ada, _mine, name, tag));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _world.LinkAsync(rules, _ada, _mine, "smp_case_tag", Guid.Empty));
    }

    // ------------------------------------------------------------------------------------------------ new rows

    [Fact]
    public async Task Portaqor_fills_the_lookup_that_a_permission_for_new_rows_needs()
    {
        Permission("smp_case", Scope.Contact, Rights.Create | Rights.Read | Rights.AppendTo, "smp_contact_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"]);
        var (id, refusal) = await _world.CreateAsync(rules, _ada, new { smp_title = "new" });
        Assert.Null(refusal);
        Assert.Equal((new Reference("contact", _ada), "new"), (Stored(id!.Value, "smp_contactid"), Stored(id.Value, "smp_title")));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, id.Value));

        // The page names somebody else: that value is not replaced silently, the row is refused.
        var withLookup = rules with { Lookups = [Ask.Link("smp_contactid", "contact", Anybody)], ChangesAccess = System.Collections.Frozen.FrozenSet.ToFrozenSet(["smp_contactid"]) };
        IsDenied((await _world.CreateAsync(withLookup, _ada, new { smp_contactid = _world.Contact() })).Refusal);
        IsDenied((await _world.CreateAsync(withLookup, _ada, new { smp_contactid = (Guid?)null })).Refusal);
        Assert.Null((await _world.CreateAsync(withLookup, _ada, new { smp_contactid = _ada })).Refusal);
    }

    /// <summary>With two permissions that could be meant nobody guesses.</summary>
    [Fact]
    public async Task Two_permissions_that_could_fill_a_lookup_refuse_the_row()
    {
        Permission("smp_case", Scope.Contact, Rights.Create | Rights.AppendTo, "smp_contact_smp_case");
        Permission("smp_case", Scope.Account, Rights.Create | Rights.AppendTo, "smp_account_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]);
        var (_, refusal) = await _world.CreateAsync(rules, _ada, new { smp_title = "new" });
        IsDenied(refusal);
        Assert.Contains("Several table permissions", refusal!.Message, StringComparison.Ordinal);
        Assert.Null((await _world.CreateAsync(rules, _ada, new { smp_title = "new", smp_accountid = _north })).Refusal);
        // With a foreign account only the other permission can be meant, and it makes the contact the owner of the row.
        var (id, _) = await _world.CreateAsync(rules, _ada, new { smp_title = "new", smp_accountid = _south });
        Assert.Equal((new Reference("account", _south), new Reference("contact", _ada)), (Stored(id!.Value, "smp_accountid"), Stored(id.Value, "smp_contactid")));
    }

    /// <summary>Under a parent: Append on the parent, Append To and Create on the new row, and the parent must be one of the contact.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_row_cannot_be_put_under_a_foreign_parent(bool withPath)
    {
        if (!withPath)
        {
            var parent = _site.Permission("cases", "smp_case", Scope.Account, Rights.Read | Rights.Append, [_role], "smp_account_smp_case");
            _site.Permission("tasks", "smp_task", Scope.Parent, Rights.Create | Rights.AppendTo, [], "smp_case_smp_task", parent);
        }

        var rules = withPath
            ? Ask.Rules(Rule.Path("company"), Privilege.Create, "smp_case", TargetKind.Create, writes: ["smp_title"], under: new UnderRule("smp_accountid", "account", input => ((CaseInput)input).CaseId))
            : Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"], under: new UnderRule("smp_caseid", "smp_case", input => ((CaseInput)input).CaseId));
        var (own, foreign) = withPath ? (_north, _south) : (_mine, _foreign);
        object values = withPath ? new { smp_title = "new" } : new { smp_name = "new" };

        var (id, refusal) = await _world.CreateAsync(rules, _ada, values, input: new CaseInput(own));
        Assert.Null(refusal);
        Assert.Equal(own, ((Reference)Stored(id!.Value, rules.Under!.Column, rules.Table!)!).Id);
        IsDenied((await _world.CreateAsync(rules, _ada, values, input: new CaseInput(foreign))).Refusal);
        IsDenied((await _world.CreateAsync(rules, _ada, values, input: new CaseInput(Guid.CreateVersion7()))).Refusal);
        // Refused before the handler runs.
        Assert.False((await _world.DecideAsync(rules, _ada, input: new CaseInput(foreign))).IsAllowed);
    }

    [Theory]
    [InlineData(Rights.Create, Rights.Read | Rights.Append)]
    [InlineData(Rights.AppendTo, Rights.Read | Rights.Append)]
    [InlineData(Rights.Create | Rights.AppendTo, Rights.Read)]
    public async Task Each_missing_privilege_refuses_a_new_child_row(Rights child, Rights above)
    {
        var parent = _site.Permission("cases", "smp_case", Scope.Account, above, [_role], "smp_account_smp_case");
        _site.Permission("tasks", "smp_task", Scope.Parent, child, [], "smp_case_smp_task", parent);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"], under: new UnderRule("smp_caseid", "smp_case", input => ((CaseInput)input).CaseId));
        IsDenied((await _world.CreateAsync(rules, _ada, new { smp_name = "new" }, input: new CaseInput(_mine))).Refusal);
    }

    /// <summary>
    /// Below a parent without Read, the rows of the own account are made, changed, linked and deleted as below any other, and those of another one
    /// are not. The parent gives nothing of itself: Append on it is still its own right, and it is not read.
    /// </summary>
    [Fact]
    public async Task Child_rows_are_written_and_linked_below_a_parent_without_Read()
    {
        var parent = _site.Permission("cases", "smp_case", Scope.Account, Rights.Append, [_role], "smp_account_smp_case");
        _site.Permission("tasks", "smp_task", Scope.Parent, Rights.All, [], "smp_case_smp_task", parent);
        var second = _d.Add("smp_case", new { smp_title = "also mine", smp_accountid = _north });
        var under = new UnderRule("smp_caseid", "smp_case", input => ((CaseInput)input).CaseId);
        var create = Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"], under: under);

        var (id, refusal) = await _world.CreateAsync(create, _ada, new { smp_name = "new" }, input: new CaseInput(_mine));
        Assert.Null(refusal);
        IsDenied((await _world.CreateAsync(create, _ada, new { smp_name = "new" }, input: new CaseInput(_foreign))).Refusal);
        var foreign = _d.Add("smp_task", new { smp_name = "foreign", smp_caseid = _foreign });

        var write = Ask.Rules(Rule.Baseline(), Privilege.Write, "smp_task", writes: ["smp_name"]);
        Assert.Null(await _world.UpdateAsync(write, _ada, id!.Value, new { smp_name = "changed" }));
        IsDenied(await _world.UpdateAsync(write, _ada, foreign, new { smp_name = "taken" }));

        var move = Ask.Rules(Rule.Baseline(), Privilege.Write, "smp_task", lookups: [Ask.Link("smp_caseid", "smp_case", Rule.Baseline())], changesAccess: ["smp_caseid"]);
        Assert.Null(await _world.UpdateAsync(move, _ada, id.Value, new { smp_caseid = second }));
        IsDenied(await _world.UpdateAsync(move, _ada, id.Value, new { smp_caseid = _foreign }));
        Assert.Equal(new Reference("smp_case", second), Stored(id.Value, "smp_caseid", "smp_task"));

        // The parent is no record of the contact: it is not read and not changed.
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine));
        Assert.Empty(await _world.ListAsync(_ada) ?? []);
        IsDenied(await _world.UpdateAsync(Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]), _ada, _mine, new { smp_title = "taken" }));

        var delete = Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_task", deletesChildRows: true);
        IsDenied(await _world.DeleteAsync(delete, _ada, foreign));
        Assert.Null(await _world.DeleteAsync(delete, _ada, id.Value));

        // Without Append on the parent nothing is put below it.
        _site.SetRights(parent, Rights.Read);
        _world.Get<AccessFacts>().ClearAll();
        IsDenied((await _world.CreateAsync(create, _ada, new { smp_name = "new" }, input: new CaseInput(_mine))).Refusal);
    }

    [Fact]
    public async Task A_parent_that_does_not_exist_is_refused_also_with_a_rule_about_the_caller()
    {
        var rules = Ask.Rules(Anybody, Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"], under: new UnderRule("smp_caseid", "smp_case", input => ((CaseInput)input).CaseId));
        Assert.Null((await _world.CreateAsync(rules, _ada, new { smp_name = "new" }, input: new CaseInput(_foreign))).Refusal);
        IsDenied((await _world.CreateAsync(rules, _ada, new { smp_name = "new" }, input: new CaseInput(Guid.CreateVersion7()))).Refusal);
    }

    [Fact]
    public async Task One_refused_row_does_not_stop_the_others()
    {
        Permission("smp_case", Scope.Account, Rights.Create | Rights.AppendTo, "smp_account_smp_case");
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], lookups: [Ask.Link("smp_accountid", "account", Anybody)], changesAccess: ["smp_accountid"]);
        var call = _world.Call(null, _ada);
        Assert.True((await _world.DecideAsync(rules, call)).IsAllowed);
        var rows = Enumerable.Range(0, 60).Select(i => RowValues.From(new { smp_title = $"{i}", smp_accountid = i % 3 == 0 ? _south : _north })).ToList();
        var answers = await _world.Access.CheckCreatesAsync(call, rules, rows, Token);
        Assert.Equal(60, answers.Count);
        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(i % 3 == 0, answers[i].Create is null);
            if (answers[i].Create is { } create) Assert.Equal($"{i}", create.Values["smp_title"]);
            else IsDenied(answers[i].Refusal);
        }
    }

    [Fact]
    public async Task An_evaluator_sees_the_values_of_a_new_row()
    {
        var rules = Ask.Rules(Rule.Custom<Evaluator>(), Privilege.Create, target: TargetKind.Create, writes: ["smp_priority"]);
        _evaluator.Answer = (question, _) => Task.FromResult(question.Changes?.GetValueOrDefault("smp_priority") is > 5 ? AccessAnswer.Deny("too high") : AccessAnswer.Allow());
        Assert.Null((await _world.CreateAsync(rules, _ada, new { smp_priority = 3 })).Refusal);
        IsDenied((await _world.CreateAsync(rules, _ada, new { smp_priority = 9 })).Refusal);
        Assert.Contains(_evaluator.Asked, question => question.Privilege.HasFlag(Privilege.Create) && question.RecordId is null && question.Changes is null);
    }

    [Fact]
    public async Task A_new_row_names_its_originator_and_no_value_of_a_page_replaces_it()
    {
        Permission("smp_task", Scope.Global, Rights.All);
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"], lookups: [Ask.Link("smp_contactid", "contact", Anybody)], changesAccess: ["smp_contactid"]);
        var (id, refusal) = await _world.CreateAsync(rules, _ada, new { smp_name = "new" });
        Assert.Null(refusal);
        Assert.Equal(new Reference("contact", _ada), Stored(id!.Value, "smp_contactid", "smp_task"));
        (id, _) = await _world.CreateAsync(rules, _ada, new { smp_name = "new", smp_contactid = _world.Contact() });
        Assert.Equal(new Reference("contact", _ada), Stored(id!.Value, "smp_contactid", "smp_task"));
    }

    // ------------------------------------------------------------------------------------------------ deletes

    [Fact]
    public async Task A_delete_that_takes_other_rows_with_it_must_say_so()
    {
        Permission("smp_task", Scope.Global, Rights.All);
        Permission("smp_step", Scope.Global, Rights.All);
        var task = _d.Add("smp_task", new { smp_name = "task" });
        var step = _d.Add("smp_step", new { smp_name = "step", smp_taskid = task });
        var refusal = await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_task"), _ada, task);
        IsDenied(refusal);
        Assert.Contains("smp_step", refusal!.Message, StringComparison.Ordinal);
        Assert.NotNull(_d.Find("smp_step", step));

        Assert.Null(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_task", deletesChildRows: true), _ada, task));
        Assert.Null(_d.Find("smp_step", step));
        // A table without children needs no declaration.
        Assert.Null(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_step"), _ada, _d.Add("smp_step", new { smp_name = "alone" })));
    }

    /// <summary>Deleting the row empties a lookup that decides about access, which would change who sees the other row.</summary>
    [Fact]
    public async Task A_delete_that_empties_an_access_column_must_say_so()
    {
        Permission("smp_region", Scope.Global, Rights.All);
        var region = _d.Add("smp_region", new { smp_name = "Coast" });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Delete, "smp_region");
        Assert.True((await _world.DecideAsync(rules, _ada, region)).IsAllowed);
        _site.Permission("by region", "smp_case", Scope.Parent, Rights.Read, [_role], "smp_region_smp_case", _site.Permission("regions", "smp_region", Scope.Global, Rights.Read, [_role]));
        _world.Get<AccessFacts>().ClearAll();
        IsDenied(await _world.DeleteAsync(rules, _ada, region));
        Assert.Null(await _world.DeleteAsync(rules with { DeletesChildRows = true }, _ada, region));
    }
}
