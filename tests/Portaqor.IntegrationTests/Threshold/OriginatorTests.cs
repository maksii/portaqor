using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.TestKit;
using Portaqor.Tether;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Which contact did it: <c>StampOriginator</c> fills its columns on every write that sends values, with every setting of <c>ActAs</c>, and no handler
/// and no input can fill them with somebody else.
/// </summary>
public sealed class OriginatorTests
{
    private static readonly string[] Title = ["smp_title"];
    private static readonly string[] Titles = ["first", "second"];

    [Theory]
    [InlineData("Standard", null, false)]
    [InlineData("Enhanced", null, false)]
    [InlineData("Enhanced", "PortalUser", false)]
    [InlineData("Standard", null, true)]
    [InlineData("Enhanced", null, true)]
    [InlineData("Enhanced", "PortalUser", true)]
    public async Task Every_write_with_values_names_the_contact_and_nobody_can_name_another(string model, string? actAs, bool job)
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.StampOriginator("smp_case", onCreate: "smp_requestedby", onUpdate: "smp_createdfor"),
            portals: [new PortalPlan("site", model == "Enhanced" ? DataModel.Enhanced : DataModel.Standard, model, ActAs: actAs)],
            prepare: d => d.Tables["smp_case"].Key("smp_TitleKey", "smp_title"));
        var (d, site) = (world.Dataverse, world.Sites["site"]);
        var role = site.Role("Customer");
        var north = d.Add("account", new { name = "North" });
        var ada = world.Contact(north, "site", role);
        var ben = d.Add("contact", new { lastname = "Ben", parentcustomerid = new Reference("account", north) });
        if (model == "Enhanced") site.MapUser(ada);
        site.Permission("own", "smp_case", Scope.Account, Rights.All, [role], "smp_account_smp_case");
        site.Permission("account", "account", Scope.Global, Rights.All, [role]);
        // Sent as the user of the contact, a lookup to the contact is a link that Dataverse asks that user about, as for any other.
        if (actAs is not null) site.Permission("self", "contact", Scope.Self, Rights.Read | Rights.AppendTo, [role]);
        var mine = d.Add("smp_case", new { smp_title = "mine", smp_accountid = north, smp_requestedby = ben, smp_createdfor = "somebody" });
        var created = new Reference("contact", ada);
        var text = $"contact:{ada:D}";
        CallState Call() => world.Call(null, ada, null, "site", job ? CallKind.Job : CallKind.Operation);
        Guid? RequestedBy(Guid id) => d.Find("smp_case", id)!["smp_requestedby"] is Reference row ? row.Id : null;
        string? ChangedBy(Guid id) => (string?)d.Find("smp_case", id)!["smp_createdfor"];
        void Named(Guid id) => Assert.Equal((ada, text), (RequestedBy(id), ChangedBy(id)));

        // A checked update changes only the column for changes.
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        var call = Call();
        Assert.True((await world.DecideAsync(rules, call, mine)).IsAllowed);
        var update = await world.Access.CheckUpdateAsync(call, rules, call.Row!, new Dictionary<string, object?> { ["smp_title"] = "changed" }, AccessWorld.Token);
        await world.Get<IDataverseConnection>().UpdateAsync(call, update, AccessWorld.Token);
        Assert.Equal((ben, text), (RequestedBy(mine), ChangedBy(mine)));
        // A handler cannot write the column: it is not declared, and a registration that declares it stops the start.
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Access.CheckUpdateAsync(
            call, rules, call.Row!, new Dictionary<string, object?> { ["smp_requestedby"] = new RowReference("contact", ben) }, AccessWorld.Token));

        // Checked new rows, one and many.
        var creating = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"]);
        var rows = Titles.Select(title => RowValues.From(new { smp_title = title })).ToList();
        call = Call();
        var answers = await world.Access.CheckCreatesAsync(call, creating, rows, AccessWorld.Token);
        Assert.All(answers, answer => Assert.Null(answer.Refusal));
        var creates = answers.Select(answer => answer.Create!).ToList();
        Assert.All(await world.Get<IDataverseConnection>().CreateManyAsync(call, creates, AccessWorld.Token), Assert.Null);
        Assert.All(creates, create => Named(create.Id));

        // Writes of the application, each with a forged value.
        var application = Call().AsApplication("test");
        var forged = new { smp_title = "forged", smp_requestedby = new RowReference("contact", ben), smp_createdfor = "system:other" };
        var one = await application.CreateAsync("smp_case", forged, AccessWorld.Token);
        Named(one);
        await application.UpdateAsync("smp_case", mine, forged with { smp_title = "forged 2" }, AccessWorld.Token);
        // An update fills the column for changes and leaves the column of the creation as it was, whatever the handler passed.
        Assert.Equal((ben, text), (RequestedBy(mine), ChangedBy(mine)));
        await application.UpdateAsync("smp_case", mine, forged with { smp_title = "forged 3", smp_requestedby = new RowReference("contact", ada) }, AccessWorld.Token);
        Assert.Equal((ben, text), (RequestedBy(mine), ChangedBy(mine)));
        var upserted = await application.UpsertAsync("smp_case", Title, forged with { smp_title = "upserted" }, AccessWorld.Token);
        Named(upserted);
        await application.UpsertAsync("smp_case", Title, forged with { smp_title = "upserted" }, AccessWorld.Token);
        Assert.Equal(text, ChangedBy(upserted));
        var many = await application.CreateManyAsync("smp_case", [forged with { smp_title = "many" }], AccessWorld.Token);
        Named(Assert.Single(many.Ids)!.Value);
        await application.UpsertManyAsync("smp_case", Title, [forged with { smp_title = "keyed" }], AccessWorld.Token);
        Named((Guid)d.Rows("smp_case").Single(row => (string?)row["smp_title"] == "keyed")["smp_caseid"]!);
        await application.UpdateManyAsync("smp_case", [new RowUpdate(mine, new { smp_createdfor = "system:other" })], AccessWorld.Token);
        Assert.Equal(text, ChangedBy(mine));

        // Nobody but a contact has a row, so the lookup is emptied and never left with the person before.
        var system = world.Call(null, null, null, "site", CallKind.Job, new Originator(OriginatorKind.System, Name: "erp")).AsApplication("test");
        var bySystem = await system.CreateAsync("smp_case", forged with { smp_title = "by system" }, AccessWorld.Token);
        Assert.Equal((null, "system:erp"), (RequestedBy(bySystem), ChangedBy(bySystem)));
    }

    /// <summary>
    /// Staff can add a permission that goes through a stamp column while Portaqor runs. Writing the column on a row that exists would then give the
    /// contact what the permission says. A new row is the contact's own and keeps its stamp.
    /// </summary>
    [Theory]
    [InlineData("Standard", null)]
    [InlineData("Enhanced", null)]
    [InlineData("Enhanced", "PortalUser")]
    public async Task A_stamp_column_that_starts_to_decide_access_is_not_written_on_a_row_that_exists(string model, string? actAs)
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.StampOriginator("smp_case", onUpdate: "smp_changedbyid"),
            portals: [new PortalPlan("site", model == "Enhanced" ? DataModel.Enhanced : DataModel.Standard, model, ActAs: actAs)],
            prepare: d => d.Tables["smp_case"].Lookup("smp_ChangedById", "contact", "smp_contact_smp_case_changed"),
            settings: new() { ["Portaqor:Decisions:MaxAge"] = "00:00:00" });
        var (d, site) = (world.Dataverse, world.Sites["site"]);
        var role = site.Role("Customer");
        var north = d.Add("account", new { name = "North" });
        var ada = world.Contact(north, "site", role);
        if (model == "Enhanced") site.MapUser(ada);
        site.Permission("team", "smp_case", Scope.Account, Rights.Read | Rights.Write | Rights.Create | Rights.Append | Rights.AppendTo, [role], "smp_account_smp_case");
        site.Permission("account", "account", Scope.Global, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        site.Permission("self", "contact", Scope.Self, Rights.Read | Rights.Append | Rights.AppendTo, [role]);
        var theirs = d.Add("smp_case", new { smp_title = "of a colleague", smp_accountid = north });
        var delete = Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true);
        var update = Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);
        var creating = Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"]);

        // Staff add it while Portaqor runs: whoever changed a case last may delete it.
        site.Permission("last editor", "smp_case", Scope.Contact, Rights.Read | Rights.Delete, [role], "smp_contact_smp_case_changed");
        Assert.NotNull(await world.DeleteAsync(delete, ada, theirs));

        var refusal = await world.UpdateAsync(update, ada, theirs, new Dictionary<string, object?> { ["smp_title"] = "typo fixed" });

        Assert.Equal(ErrorCode.Denied, refusal?.Code);
        Assert.StartsWith("StampOriginator(smp_case): 'smp_changedbyid' decides about access", refusal!.Message, StringComparison.Ordinal);
        Assert.NotNull(await world.DeleteAsync(delete, ada, theirs));
        Assert.NotNull(d.Find("smp_case", theirs));

        var explained = await world.Access.ExplainOperationAsync(
            new AccessRequest { Call = world.Call(null, ada, null, "site"), Rules = update, RecordId = theirs, MaxAge = TimeSpan.Zero }, null, "nothing.", "smp_case", AccessWorld.Token);
        Assert.Contains($"An update of a row of 'smp_case' is denied. {refusal.Message}", explained);
        await world.Get<RegistrationReview>().NoteAsync(world.Environment("main"), TimeSpan.Zero, AccessWorld.Token);
        Assert.Contains(world.Get<Notices>().Current, notice => notice.Text.StartsWith("StampOriginator(smp_case): 'smp_changedbyid' decides about access", StringComparison.Ordinal));

        // The stamp of a new row is part of what the contact creates.
        var (id, create) = await world.CreateAsync(creating, ada, new { smp_title = "new" }, "site");
        Assert.Null(create);
        Assert.Equal(ada, ((Reference)d.Find("smp_case", id!.Value)!["smp_changedbyid"]!).Id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("PortalUser", false)]
    public async Task As_the_user_of_the_contact_the_stamp_needs_Append_To_on_contact(string? actAs, bool allowed)
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.StampOriginator("smp_case", onCreate: "smp_requestedby"), portals: [new PortalPlan("site", DataModel.Enhanced, "Enhanced", ActAs: actAs)]);
        var (d, site) = (world.Dataverse, world.Sites["site"]);
        var role = site.Role("Customer");
        var north = d.Add("account", new { name = "North" });
        var ada = world.Contact(north, "site", role);
        site.MapUser(ada);
        site.Permission("own", "smp_case", Scope.Account, Rights.All, [role], "smp_account_smp_case");
        site.Permission("account", "account", Scope.Global, Rights.All, [role]);

        var (id, refusal) = await world.CreateAsync(
            Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"]), ada, new { smp_title = "new" }, "site");

        Assert.Equal(allowed, refusal is null);
        if (!allowed) Assert.Contains("prvAppendToContact", refusal!.Message, StringComparison.Ordinal);
        else Assert.Equal(ada, ((Reference)d.Find("smp_case", id!.Value)!["smp_requestedby"]!).Id);
    }
}
