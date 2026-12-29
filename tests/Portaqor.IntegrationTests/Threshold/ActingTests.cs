using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Hosting;
using Portaqor.Definitions;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>
/// Sites with enhanced authorization: as whom each request is sent. Each request is seen here, against the fake Dataverse. That the simulated
/// Dataverse refuses an application without either privilege is shown by <see cref="Solution.SolutionMirageTests"/>.
/// </summary>
public sealed class ActingTests : IAsyncLifetime
{
    private const string Header = "MSCRMCallerID";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private PowerPagesSite _site = null!;
    private Guid _role, _north, _ada, _ben, _adaUser, _benUser, _ofAda, _ofBen, _application;

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser"), new PortalPlan("classic")], time: _time,
            settings: PathTests.Settings("granted", "read write create", "smp_case via smp_contactid"));
        (_d, _site) = (_world.Dataverse, _world.Sites["enhanced"]);
        _role = _site.Role("Agent");
        _site.Permission("own", "smp_case", Scope.Contact, Rights.All, [_role], "smp_contact_smp_case");
        // Portaqor sets the lookup of a new row itself, which appends to the contact.
        _site.Permission("me", "contact", Scope.Self, Rights.All, [_role]);
        var classic = _world.Sites["classic"];
        var other = classic.Role("Agent");
        classic.Permission("own", "smp_case", Scope.Contact, Rights.All, [other], "smp_contact_smp_case");
        classic.Permission("me", "contact", Scope.Self, Rights.All, [other]);
        _north = _d.Add("account", new { name = "North" });
        _ada = _world.Contact(_north, "enhanced", _role);
        _ben = _world.Contact(_north, "enhanced", _role);
        classic.Assign(_ada, other);
        (_adaUser, _benUser) = (_site.MapUser(_ada), _site.MapUser(_ben));
        _ofAda = _d.Add("smp_case", new { smp_title = "ada", smp_contactid = _ada });
        _ofBen = _d.Add("smp_case", new { smp_title = "ben", smp_contactid = _ben });
        _application = _d.Applications.Single(application => application.Name == "pages").UserId;
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private IEnumerable<Portaqor.Testing.DataverseRequest> RowRequests(int after = 0) => _d.Requests.Operations.Where(request =>
        request.Number > after && (request.Table == "smp_case" || request.Address.Contains("RetrievePrincipalAccess", StringComparison.Ordinal))
        && !request.Address.StartsWith("EntityDefinitions", StringComparison.Ordinal));

    private static DataRules Change => Ask.Rules(Rule.Baseline(), Privilege.Write, writes: ["smp_title"]);

    private static DataRules New => Ask.Rules(Rule.Baseline(), Privilege.Create, target: TargetKind.Create, writes: ["smp_title"], changesAccess: ["smp_contactid"]);

    /// <summary>Read, list, create, change and delete of one contact.</summary>
    private async Task WorkAsync(Guid contact, Guid row, Rule rule, string site)
    {
        Assert.True(await _world.MayAsync(Privilege.Read, contact, row, rule, site: site));
        Assert.Contains(row, (await _world.ListAsync(contact, rule, site: site))!);
        Assert.Null(await _world.UpdateAsync(Change with { Rule = rule }, contact, row, new { smp_title = "changed" }, site));
    }

    /// <summary>Dataverse filters a list by what the user may read, so a list of what the contact may change needs the filter of Portaqor.</summary>
    [Fact]
    public async Task A_list_that_needs_more_than_read_holds_only_the_rows_with_that_right()
    {
        var reader = _site.Role("Reader");
        _site.Permission("all of the account", "smp_case", Scope.Account, Rights.Read, [reader], "smp_account_smp_case");
        _site.Assign(_ada, reader);
        var shared = _d.Add("smp_case", new { smp_title = "shared", smp_accountid = _north });
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Read, target: TargetKind.List);

        HashSet<Guid> expected = [_ofAda, shared];
        Assert.Equal(expected, (await RowsAsync(rules)).ToHashSet());
        Assert.Equal([_ofAda], await RowsAsync(rules with { Also = Privilege.Write }));

        async Task<List<Guid>> RowsAsync(DataRules rules)
        {
            var call = _world.Call(null, _ada, null, "enhanced");
            var decision = await _world.DecideAsync(rules, call);
            Assert.True(decision.IsAllowed, decision.Reason);
            var page = await _world.Get<IDataverseConnection>().QueryAsync(call, decision.Access!, rules, FetchQuery.From("smp_case"), new PageRequest(), AccessWorld.Token);
            return [.. page.Items.Select(row => row.Id)];
        }
    }

    [Fact]
    public async Task Every_request_for_rows_of_the_baseline_names_the_user_and_nothing_else_does()
    {
        await WorkAsync(_ada, _ofAda, Rule.Baseline(), "enhanced");
        var (id, refusal) = await _world.CreateAsync(New, _ada, new { smp_title = "new" }, "enhanced");
        Assert.Null(refusal);
        Assert.Null(await _world.DeleteAsync(Ask.Rules(Rule.Baseline(), Privilege.Delete, deletesChildRows: true), _ada, id!.Value, "enhanced"));
        Assert.NotEmpty(RowRequests());
        Assert.All(RowRequests(), request => Assert.Equal((_adaUser, _adaUser.ToString("D")), (request.ActingUser, request.Headers.GetValueOrDefault(Header))));
        Assert.All(_d.Requests.Operations.Except(RowRequests()), request => Assert.DoesNotContain(Header, request.Headers.Keys, StringComparer.OrdinalIgnoreCase));

        // A standard site, a path, and rules about the caller alone: the application as ever.
        var before = _d.Requests.Count;
        await WorkAsync(_ada, _ofAda, Rule.Baseline(), "classic");
        await WorkAsync(_ada, _ofAda, Rule.Path("granted"), "enhanced");
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _ofBen, Rule.Roles("Agent"), site: "enhanced"));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _ofBen, Rule.SignedIn(), site: "enhanced"));
        // Links: under a rule about the caller alone, and of code that runs as the application.
        var tag = _d.Add("smp_tag", new { smp_name = "pump" });
        var link = Ask.Rules(Rule.Roles("Agent"), Privilege.Write, links: [Ask.Link("smp_case_tag", "smp_tag", Rule.Roles("Agent"))]);
        Assert.Null(await _world.LinkAsync(link, _ada, _ofBen, "smp_case_tag", tag, site: "enhanced"));
        Assert.Null(await _world.LinkAsync(link, _ada, _ofBen, "smp_case_tag", tag, unlink: true, site: "enhanced"));
        var application = _world.Call(null, null, null, "enhanced").AsApplication("test");
        await application.LinkAsync(new("smp_case", _ofAda), "smp_case_tag", new("smp_tag", tag), AccessWorld.Token);
        await application.UnlinkAsync(new("smp_case", _ofAda), "smp_case_tag", new("smp_tag", tag), AccessWorld.Token);
        Assert.Equal(4, _d.Requests.Operations.Count(request => request.Number > before && request.Address.Contains("$ref", StringComparison.Ordinal)));
        Assert.NotEmpty(RowRequests(before));
        Assert.All(_d.Requests.Operations.Where(request => request.Number > before), request =>
        {
            Assert.DoesNotContain(Header, request.Headers.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.NotEqual(_adaUser, request.ActingUser);
        });
    }

    [Fact]
    public async Task Two_contacts_at_once_never_mix_also_in_batches()
    {
        // Without the bulk messages the rows of one write go as parts of one batch, each with its own header.
        _d.Tables["smp_case"].WithoutBulkMessages();

        async Task ManyAsync(Guid contact, Guid row, string name)
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await _world.MayAsync(Privilege.Read, contact, row, site: "enhanced"));
                Assert.Equal([row], await _world.ListAsync(contact, site: "enhanced") is { } found ? found.Where(id => id == _ofAda || id == _ofBen) : []);
                var call = _world.Call(null, contact, null, "enhanced");
                Assert.True((await _world.DecideAsync(New, call)).IsAllowed);
                var answers = await _world.Access.CheckCreatesAsync(call, New, [RowValues.From(new { smp_title = name }), RowValues.From(new { smp_title = name })], AccessWorld.Token);
                Assert.All(await _world.Get<IDataverseConnection>().CreateManyAsync(call, [.. answers.Select(answer => answer.Create!)], AccessWorld.Token), Assert.Null);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 4).SelectMany(_ => new[] { ManyAsync(_ada, _ofAda, "of ada"), ManyAsync(_ben, _ofBen, "of ben") }));

        var rows = _d.Rows("smp_case").Where(row => row["smp_title"] is "of ada" or "of ben").ToList();
        Assert.Equal(80, rows.Count);
        Assert.All(rows, row => Assert.Equal(
            row["smp_title"] is "of ada" ? (_ada, _adaUser, _application) : (_ben, _benUser, _application),
            (row.LookupId("smp_contactid")!.Value, row.LookupId("createdby")!.Value, row.LookupId("createdonbehalfby")!.Value)));
        // Portaqor also reads table definitions in batches, as itself.
        var batches = _d.Requests.All.Where(request => request.Table == "$batch" && request.Parts.Any(part => part.Method == "POST")).ToList();
        Assert.NotEmpty(batches);
        Assert.All(batches, batch => Assert.Single(batch.Parts.Select(part => part.Headers.GetValueOrDefault(Header)).Distinct()));
        Assert.All(batches.SelectMany(batch => batch.Parts), part => Assert.Contains(part.ActingUser, new[] { _adaUser, _benUser }));
    }

    [Fact]
    public async Task A_row_that_is_written_names_the_user_of_the_contact_and_the_application_behind_it()
    {
        var (id, refusal) = await _world.CreateAsync(New, _ada, new { smp_title = "new" }, "enhanced");
        Assert.Null(refusal);
        var row = _d.Find("smp_case", id!.Value)!;
        Assert.Equal((_adaUser, _application), (row.LookupId("createdby")!.Value, row.LookupId("createdonbehalfby")!.Value));

        Assert.Null(await _world.UpdateAsync(Change, _ada, _ofAda, new { smp_title = "changed" }, "enhanced"));
        row = _d.Find("smp_case", _ofAda)!;
        Assert.Equal((_adaUser, _application), (row.LookupId("modifiedby")!.Value, row.LookupId("modifiedonbehalfby")!.Value));
    }

    /// <summary>The check reads the version of the row, and the write is bound to it, as on every site.</summary>
    [Fact]
    public async Task A_change_of_a_row_that_was_changed_after_its_check_is_a_conflict()
    {
        var call = _world.Call(null, _ada, null, "enhanced");
        Assert.True((await _world.DecideAsync(Change, call, _ofAda)).IsAllowed);
        var update = await _world.Access.CheckUpdateAsync(call, Change, call.Row!, RowValues.From(new { smp_title = "mine" }), AccessWorld.Token);
        _d.Update("smp_case", _ofAda, new { smp_title = "theirs" });

        var refused = await Assert.ThrowsAsync<PortaqorException>(async () => await _world.Get<IDataverseConnection>().UpdateAsync(call, update, AccessWorld.Token));

        Assert.Equal(ErrorCode.Conflict, refused.Code);
        Assert.Equal("theirs", _d.Find("smp_case", _ofAda)!["smp_title"]);
    }

    /// <summary>Dataverse applies what it holds for the user at once, while Portaqor's copies still say the old thing.</summary>
    [Fact]
    public async Task A_right_that_Dataverse_no_longer_gives_the_user_ends_at_once()
    {
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _ofAda, site: "enhanced"));
        _site.Lagging = true;
        _d.Update("recordfilter", _site.RecordFilterOf(_role, Rights.Read, "smp_case"), new
        {
            fetchxml = """<fetch><entity name="smp_case"><filter><condition attribute="smp_title" operator="eq" value="nothing"/></filter></entity></fetch>""",
        });

        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _ofAda, site: "enhanced"));
        Assert.Empty((await _world.ListAsync(_ada, site: "enhanced"))!);
    }

    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("prvActOnBehalfOfAnotherUser", 2)]
    [InlineData("prvPortalApplication", 2)]
    public async Task The_start_and_explain_name_the_missing_role(string lost, int errors)
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException()),
            portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser")]);
        var role = world.Site.Role("Agent");
        world.Site.Permission("all", "smp_case", Scope.Global, Rights.Read, [role]);
        var ada = world.Contact(null, null, role);
        world.Site.MapUser(ada);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "case" });
        world.Dataverse.Role("Portaqor").Revoke(lost);
        var report = new StartupReport();
        await world.Services.GetServices<IEnvironmentCheck>().OfType<ActingCheck>().Single().CheckAsync(report, world.Environment(), AccessWorld.Token);

        // The pages and the jobs application, each with its own message.
        // A warning, so that one portal that cannot work does not stop the others.
        Assert.Empty(report.Errors);
        Assert.Equal(errors, report.Warnings.Count);
        Assert.All(report.Warnings, error => Assert.Contains("Portaqor Act For Contacts", error, StringComparison.Ordinal));
        Assert.All(report.Warnings, error => Assert.Contains(lost, error, StringComparison.Ordinal));
        var explained = string.Join('\n', await world.Access.ExplainAsync(Ask.Request(world, ada, row), AccessWorld.Token));
        Assert.Equal(errors > 0, explained.Contains("Portaqor Act For Contacts", StringComparison.Ordinal));
    }

    /// <summary>A site that keeps the default needs no role to act: the start and <c>explain</c> say nothing about it, and no request names a user.</summary>
    [Fact]
    public async Task With_the_default_nothing_asks_for_the_role_and_nothing_names_a_user()
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Operation<CaseInput, None>("case.read").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException()),
            portals: [new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")]);
        var role = world.Site.Role("Agent");
        world.Site.Permission("all", "smp_case", Scope.Global, Rights.All, [role]);
        var ada = world.Contact(null, null, role);
        world.Site.MapUser(ada);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "case" });
        // Whatever the role of the application holds: nobody grants it the two privileges here.
        var report = new StartupReport();

        await world.Services.GetServices<IEnvironmentCheck>().OfType<ActingCheck>().Single().CheckAsync(report, world.Environment(), AccessWorld.Token);
        Assert.True(await world.MayAsync(Privilege.Read, ada, row));
        var explained = string.Join('\n', await world.Access.ExplainAsync(Ask.Request(world, ada, row), AccessWorld.Token));

        Assert.Empty(report.Errors);
        Assert.Empty(report.Warnings);
        Assert.DoesNotContain("Portaqor Act For Contacts", explained, StringComparison.Ordinal);
        Assert.DoesNotContain(world.Dataverse.Requests.Operations, request => request.Headers.ContainsKey("MSCRMCallerID"));
    }

    /// <summary>With an empty caller header Dataverse would run a request as the application.</summary>
    [Fact]
    public void A_user_without_an_ID_is_never_sent()
    {
        Assert.Throws<InvalidOperationException>(() => MappedUser.Of(Guid.Empty));
    }
}
