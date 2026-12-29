using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Reading rows for a call: values, columns, filters, pages and labels.</summary>
public sealed class ReadTests : IAsyncLifetime
{
    private TetherWorld _world = null!;
    private Guid _account, _region, _contact, _case;

    private static readonly RowAccess Everything = new RowAccess.Application(RowPredicate.Everything);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _world = await TetherWorld.StartAsync(p =>
        {
            p.Operation<PageInput, Page<Row>>("case.list").OnList("smp_case").Reads("smp_title", "smp_number", "smp_kind", "smp_accountid", "smp_regionid", "smp_priority")
                .ReadsFrom("smp_region", "smp_name").ReadsFrom("contact", "firstname").Allow(Rule.SignedIn())
                .Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<PageInput, Page<Row>>("case.other").OnList("smp_case").Reads("smp_title").Allow(Rule.SignedIn())
                .Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<PageInput, Page<Row>>("case.tagged").OnList("smp_case").Reads("smp_title").ReadsFrom("smp_tag", "smp_name").Allow(Rule.SignedIn())
                .Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<PageInput, Page<Row>>("case.staff").OnList("smp_case").Reads("smp_title").ReadsFrom("systemuser", "fullname").ReadsFrom("team", "name")
                .Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        });
        var d = _world.Dataverse;
        _account = d.Add("account", new { name = "North" });
        _region = d.Add("smp_region", new { smp_name = "Coast" });
        _contact = d.Add("contact", new { firstname = "Ada", lastname = "Example", parentcustomerid = new Reference("account", _account) });
        _case = d.Add("smp_case", new
        {
            smp_title = "Pump <&\"'> 雪", smp_number = "C-1", smp_priority = 3, smp_cost = 12.50m, smp_urgent = true, smp_kind = 2, smp_channels = (int[])[1, 3],
            smp_dueat = new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Utc), smp_boughton = new DateOnly(2026, 1, 2),
            smp_accountid = _account, smp_regionid = _region, smp_customerid = new Reference("contact", _contact),
        });
        d.Requests.Clear();
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    internal sealed record Summary(string Smp_Number, [property: JsonPropertyName("smp_kind@label")] string Kind,
        [property: JsonPropertyName("region.smp_name")] string Region);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_selection_the_result_type_names_the_columns(bool declared)
    {
        var call = _world.Call("case.list");
        call.Renew(Decision.Allowed(new AuthorizationInfo("test", []), Everything));
        var query = FetchQuery.Parse($"""
            <fetch><entity name="smp_case">
                <link-entity name="smp_region" from="smp_regionid" to="smp_regionid" alias="region"/>
            </entity></fetch>
            """);
        var page = declared ? await call.List.QueryAsync<Summary>(query, new PageRequest(), Token)
            : await call.AsApplication("test").QueryAsync<Summary>(query, new PageRequest(), Token);
        Assert.Equal(new Summary("C-1", "Return", "Coast"), Assert.Single(page.Items));
        if (!declared)
        {
            var all = new List<Summary>();
            await foreach (var item in call.AsApplication("test").QueryAllAsync<Summary>(query, Token)) all.Add(item);
            Assert.Equal(page.Items, all);
        }

        Assert.Empty(query.Root.Columns);
        Assert.Empty(query.Root.Links.Single().Columns);
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.List.QueryAsync<Summary>(query.Select("smp_number"), new PageRequest(), Token));
        var other = _world.Call("case.other");
        other.Renew(Decision.Allowed(new AuthorizationInfo("test", []), Everything));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.List.QueryAsync<WriteTests.CaseRow>(FetchQuery.From("smp_case"), new PageRequest(), Token));
    }

    [Fact]
    public async Task An_inferred_column_needs_a_matching_join_even_when_the_result_is_empty()
    {
        var call = _world.Call("case.list");
        var query = FetchQuery.From("smp_case").Where("smp_number", Comparison.Equal, "missing");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => call.AsApplication("test").QueryAsync<Summary>(query, new PageRequest(), Token));
        Assert.Contains("region", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_log_line_of_a_read_without_a_call_names_its_environment()
    {
        await _world.Application.QueryAsync(_world.Environment, FetchQuery.From("smp_case").Select("smp_title"), DataversePurpose.Pages, Token);

        var line = Assert.Single(_world.Logs.Entries, entry => entry.Contains("Query for", StringComparison.Ordinal));
        Assert.Contains("of the environment main", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_request_reads_a_row_with_every_kind_of_column()
    {
        var call = _world.Call("case.list");
        await _world.Catalog.FindAsync(_world.Environment, "smp_case", Token);
        foreach (var table in new[] { "smp_region", "contact", "account" }) await _world.Catalog.FindAsync(_world.Environment, table, Token);
        string[] columns =
        [
            "smp_title", "smp_priority", "smp_cost", "smp_urgent", "smp_kind", "smp_channels", "smp_dueat", "smp_boughton", "smp_accountid", "smp_regionid", "smp_customerid",
            "smp_description", "smp_caseid",
        ];

        CheckedRow? row = null;
        Assert.Equal(1, await _world.Dataverse.Requests.CountDuringAsync(async () => row = await _world.Connection.FindAsync(call, Everything, "smp_case", _case, columns, Token)));

        var values = row!.Values;
        Assert.Equal(_case, row.Id);
        Assert.Equal("Pump <&\"'> 雪", values.Get<string>("smp_title"));
        Assert.Equal(3, values.Get<int>("smp_priority"));
        Assert.Equal(12.50m, values.Get<decimal>("smp_cost"));
        Assert.True(values.Get<bool>("smp_urgent"));
        Assert.Equal(2, values.Get<int>("smp_kind"));
        Assert.Equal("Return", values.Get<string>("smp_kind@label"));
        Assert.Equal([1, 3], values.Get<int[]>("smp_channels")!);
        Assert.Equal(new DateTimeOffset(2026, 5, 4, 3, 2, 1, TimeSpan.Zero), values.Get<DateTimeOffset>("smp_dueat"));
        Assert.Equal(new DateOnly(2026, 1, 2), values.Get<DateOnly>("smp_boughton"));
        Assert.Equal(new RowReference("account", _account), values.Get<RowReference>("smp_accountid"));
        Assert.Equal(new RowReference("contact", _contact), values.Get<RowReference>("smp_customerid"));
        Assert.Equal(_case, values.Get<Guid>("smp_caseid"));
        // It was asked for and is empty, so it is null and not missing.
        Assert.Null(values.Get<string>("smp_description"));
        Assert.Equal(_world.Dataverse.Find("smp_case", _case)!.ETag, row.ETag);
        Assert.True(call.Timings[CallPart.Dataverse] > TimeSpan.Zero);
    }

    [Fact]
    public async Task The_name_of_a_linked_row_needs_a_declaration()
    {
        var values = (await _world.Connection.FindAsync(_world.Call("case.list"), Everything, "smp_case", _case, ["smp_accountid", "smp_regionid"], Token))!.Values;

        // "ReadsFrom" names the region and not the account.
        Assert.Equal("Coast", values.Get<string>("smp_regionid@label"));
        Assert.Throws<InvalidOperationException>(() => values.Get<string>("smp_accountid@label"));
        Assert.DoesNotContain("North", JsonSerializer.Serialize(values), StringComparison.Ordinal);

        var other = (await _world.Connection.FindAsync(_world.Call("case.other"), Everything, "smp_case", _case, ["smp_regionid"], Token))!.Values;
        Assert.Throws<InvalidOperationException>(() => other.Get<string>("smp_regionid@label"));
    }

    [Fact]
    public async Task A_row_that_is_not_allowed_looks_like_a_missing_one()
    {
        var call = _world.Call("case.list");
        var foreign = new RowAccess.Application(RowPredicate.Equal("smp_accountid", Guid.NewGuid()));

        Assert.Null(await _world.Connection.FindAsync(call, foreign, "smp_case", _case, ["smp_title"], Token));
        Assert.Null(await _world.Connection.FindAsync(call, Everything, "smp_case", Guid.NewGuid(), ["smp_title"], Token));
        Assert.NotNull(await _world.Connection.FindAsync(call, new RowAccess.Application(RowPredicate.Equal("smp_accountid", _account)), "smp_case", _case, ["smp_title"], Token));
    }

    [Fact]
    public async Task Without_access_no_request_is_sent()
    {
        var call = _world.Call("case.list");
        var rules = call.Definition!.Data;
        var refused = new RowAccess.Refused("test");

        Assert.Equal(0, await _world.Dataverse.Requests.CountDuringAsync(async () =>
        {
            Assert.Null(await _world.Connection.FindAsync(call, refused, "smp_case", _case, ["smp_title"], Token));
            var page = await _world.Connection.QueryAsync(call, refused, rules, FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token);
            Assert.Empty(page.Items);
            Assert.Null(page.NextToken);
            Assert.Equal([false, false], await _world.Connection.ExistAsync(call, [("account", RowPredicate.Nothing), ("contact", RowPredicate.Nothing)], Token));
            Assert.Equal([], await _world.Application.FindIdsAsync(_world.Environment, "account", RowPredicate.Nothing, 900, DataversePurpose.Pages, Token));
            Assert.Equal([], await _world.Application.FindWithDescendantsAsync(_world.Environment, "account", [], 900, DataversePurpose.Pages, Token));
        }) - Metadata());
        int Metadata() => _world.Dataverse.Requests.All.Count(request => request.Parts.Any(part => part.Address.Contains("EntityDefinitions", StringComparison.Ordinal)));
    }

    /// <summary>The filter that a consumer writes can only make the list smaller.</summary>
    [Theory]
    [InlineData("<filter type='or'><condition attribute='smp_title' operator='not-null'/><condition attribute='smp_title' operator='null'/></filter>")]
    [InlineData("<filter type='or'><condition attribute='smp_number' operator='eq' value='X'/><filter type='or'><condition attribute='smp_title' operator='not-null'/></filter></filter>")]
    [InlineData("<filter><link-entity name='contact' from='contactid' to='smp_customerid' link-type='not any'/></filter>")]
    [InlineData("<filter><condition attribute='smp_title' operator='not-null'/></filter><filter type='or'><condition attribute='smp_number' operator='not-null'/></filter>")]
    [InlineData("<link-entity name='smp_region' from='smp_regionid' to='smp_regionid' link-type='outer' alias='r'><attribute name='smp_name'/></link-entity>")]
    public async Task A_filter_of_the_handler_never_widens_the_list(string filter)
    {
        var (mine, other) = (_world.Dataverse.Add("account", new { name = "Mine" }), _account);
        var allowed = new List<Guid>();
        for (var i = 0; i < 6; i++) allowed.Add(_world.Dataverse.Add("smp_case", new { smp_title = $"Mine {i}", smp_number = $"M-{i}", smp_accountid = mine, smp_regionid = _region }));
        for (var i = 0; i < 6; i++) _world.Dataverse.Add("smp_case", new { smp_title = $"Other {i}", smp_number = $"O-{i}", smp_accountid = other });
        var call = _world.Call("case.list");
        var query = TetherWorld.Parse(($"<fetch><entity name='smp_case'><attribute name='smp_title'/>{filter}</entity></fetch>"));

        var page = await _world.Connection.QueryAsync(call, new RowAccess.Application(RowPredicate.Equal("smp_accountid", mine)), call.Definition!.Data, query, new PageRequest(Size: 500), Token);

        Assert.NotEmpty(page.Items);
        Assert.Subset(allowed.ToHashSet(), page.Items.Select(row => row.Id).ToHashSet());
    }

    [Theory]
    [InlineData("<attribute name='smp_secret'/>")]
    [InlineData("<attribute name='smp_nothing'/>")]
    [InlineData("<attribute name='smp_title'/><order attribute='smp_secret'/>")]
    [InlineData("<filter><condition attribute='smp_secret' operator='begins-with' value='a'/></filter>")]
    [InlineData("<filter type='or'><condition attribute='smp_title' operator='null'/><filter><condition attribute='smp_secret' operator='not-null'/></filter></filter>")]
    [InlineData("<link-entity name='smp_region' from='smp_regionid' to='smp_regionid' alias='r'><attribute name='smp_code'/></link-entity>")]
    [InlineData("<link-entity name='smp_region' from='smp_regionid' to='smp_regionid' alias='r'><filter><condition attribute='smp_code' operator='not-null'/></filter></link-entity>")]
    [InlineData("<link-entity name='smp_region' from='smp_regionid' to='smp_regionid' alias='r'/><order entityname='r' attribute='smp_code'/>")]
    [InlineData("<link-entity name='smp_region' from='smp_regionid' to='smp_regionid' alias='r'/><filter><condition entityname='r' attribute='smp_code' operator='null'/></filter>")]
    [InlineData("<filter><link-entity name='smp_region' from='smp_regionid' to='smp_regionid' link-type='any'><filter><condition attribute='smp_code' operator='eq' value='1'/></filter></link-entity></filter>")]
    // Not declared at all, and joined over columns that are no relationship.
    [InlineData("<link-entity name='account' from='accountid' to='smp_accountid' alias='a'/>")]
    [InlineData("<link-entity name='smp_task' from='smp_caseid' to='smp_caseid' alias='t'/>")]
    [InlineData("<link-entity name='smp_region' from='smp_name' to='smp_title' alias='r'/>")]
    [InlineData("<link-entity name='contact' from='contactid' to='smp_accountid' alias='c'/>")]
    // The mark of a link table opens none.
    [InlineData("<link-entity name='smp_case_tag' from='smp_caseid' to='smp_caseid' intersect='true'/>")]
    [InlineData("<link-entity name='account' from='accountid' to='smp_accountid' intersect='true'/>")]
    [InlineData("<filter><link-entity name='smp_case_tag' from='smp_caseid' to='smp_caseid' link-type='any' intersect='true'/></filter>")]
    [InlineData("<link-entity name='contact' from='contactid' to='smp_customerid' alias='c'><attribute name='adx_identity_passwordhash'/></link-entity>")]
    public async Task An_undeclared_column_or_join_is_refused_before_anything_is_sent(string content)
    {
        var call = _world.Call("case.list");
        foreach (var table in new[] { "smp_case", "smp_region", "contact", "account", "smp_task", "smp_case_tag" }) await _world.Catalog.FindAsync(_world.Environment, table, Token);
        var query = TetherWorld.Parse(($"<fetch><entity name='smp_case'>{content}</entity></fetch>"));

        Assert.Equal(0, await _world.Dataverse.Requests.CountDuringAsync(() => Assert.ThrowsAsync<InvalidOperationException>(
            () => _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, query, new PageRequest(), Token))));
    }

    /// <summary>The table between users and teams is protected, although both of them can be joined for their names.</summary>
    [Fact]
    public async Task A_protected_table_is_not_joined_as_the_table_between_two_declared_ones()
    {
        var call = _world.Call("case.staff");
        foreach (var table in new[] { "smp_case", "systemuser", "team", "teammembership" }) await _world.Catalog.FindAsync(_world.Environment, table, Token);
        var query = TetherWorld.Parse((
            "<fetch><entity name='smp_case'><attribute name='smp_title'/><link-entity name='systemuser' from='systemuserid' to='ownerid' alias='u'><attribute name='fullname'/>"
            + "<link-entity name='teammembership' from='systemuserid' to='systemuserid'><link-entity name='team' from='teamid' to='teamid' alias='t'><attribute name='name'/></link-entity></link-entity></link-entity></entity></fetch>"));

        Assert.Equal(0, await _world.Dataverse.Requests.CountDuringAsync(() => Assert.ThrowsAsync<InvalidOperationException>(
            () => _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, query, new PageRequest(), Token))));
    }

    /// <summary>The form that tools of Dataverse write for a many-to-many relationship.</summary>
    [Fact]
    public async Task A_link_table_gives_the_same_rows_with_and_without_its_mark()
    {
        var call = _world.Call("case.tagged");
        var tag = _world.Dataverse.Add("smp_tag", new { smp_name = "Urgent" });
        await call.AsApplication("test").LinkAsync(new("smp_case", _case), "smp_case_tag", new("smp_tag", tag), Token);
        _world.Dataverse.Add("smp_case", new { smp_title = "Without a tag" });
        await ReadAsync("");
        _world.Dataverse.Requests.Clear();

        var plain = await ReadAsync("");
        Assert.Equal([(_case, "Urgent")], plain.Rows);
        foreach (var mark in (string[])["intersect='true'", "intersect='false'"])
        {
            var marked = await ReadAsync(mark);
            Assert.Equal(plain.Rows, marked.Rows);
            // Also the same request, so that the limits and the token of a page cannot tell them apart.
            Assert.Equal(plain.Sent, marked.Sent);
        }

        async Task<((Guid, string?)[] Rows, string Sent)> ReadAsync(string mark)
        {
            var query = TetherWorld.Parse(
                $"<fetch><entity name='smp_case'><attribute name='smp_title'/><link-entity name='smp_case_tag' from='smp_caseid' to='smp_caseid' {mark}>"
                + "<link-entity name='smp_tag' from='smp_tagid' to='smp_tagid' alias='t'><attribute name='smp_name'/></link-entity></link-entity></entity></fetch>");
            var page = await _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, query, new PageRequest(), Token);
            return ([.. page.Items.Select(row => (row.Id, row.Get<string>("t.smp_name")))], _world.Dataverse.Requests.For("smp_case")[^1].DecodedAddress);
        }
    }

    [Fact]
    public async Task Declared_columns_of_joined_tables_come_with_their_alias()
    {
        var call = _world.Call("case.list");
        var query = TetherWorld.Parse((
            "<fetch><entity name='smp_case'><attribute name='smp_title'/><link-entity name='smp_region' from='smp_regionid' to='smp_regionid' alias='r' link-type='outer'><attribute name='smp_name'/></link-entity>"
            + "<link-entity name='contact' from='contactid' to='smp_customerid' alias='who' link-type='outer'><attribute name='firstname'/></link-entity></entity></fetch>"));
        _world.Dataverse.Add("smp_case", new { smp_title = "Alone" });

        var page = await _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, query, new PageRequest(), Token);

        var rows = page.Items.ToDictionary(row => row.Get<string>("smp_title")!, row => (row.Get<string>("r.smp_name"), row.Get<string>("who.firstname")));
        Assert.Equal(("Coast", "Ada"), rows["Pump <&\"'> 雪"]);
        Assert.Equal((null, null), rows["Alone"]);
    }

    [Theory]
    [InlineData(null, 50)]
    [InlineData(500, 500)]
    [InlineData(501, null)]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    public async Task A_page_has_fifty_rows_by_default_and_five_hundred_at_most(int? size, int? expected)
    {
        for (var i = 0; i < 520; i++) _world.Dataverse.Add("smp_case", new { smp_title = "x" });
        var call = _world.Call("case.list");
        Task<Page<Row>> Read() => _world.Connection.QueryAsync(
            call, Everything, call.Definition!.Data, FetchQuery.From("smp_case").Select("smp_title"), size is { } some ? new PageRequest(Size: some) : new PageRequest(), Token);

        if (expected is { } count)
        {
            var page = await Read();
            Assert.Equal(count, page.Items.Count);
            Assert.NotNull(page.NextToken);
        }
        else
        {
            Assert.Equal(ErrorCode.Invalid, (await Assert.ThrowsAsync<PortaqorException>(Read)).Code);
        }
    }

    [Theory]
    [InlineData("smp_priority", false)]
    [InlineData("smp_priority", true)]
    [InlineData("smp_kind", false)]
    [InlineData(null, false)]
    public async Task Walking_all_pages_gives_every_row_once(string? order, bool descending)
    {
        for (var i = 0; i < 95; i++) _world.Dataverse.Add("smp_case", new { smp_title = $"T{i}", smp_priority = i % 3, smp_kind = (i % 2) + 1 });
        var call = _world.Call("case.list", input: new PageInput(null, "all"));
        var query = FetchQuery.From("smp_case").Select("smp_title");
        if (order is not null) query = query.OrderBy(order, descending);
        var seen = new List<Guid>();
        string? token = null;
        do
        {
            // The token is a part of the next input, like in a real operation.
            call.Input = new PageInput(token, "all");
            var page = await _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, query, new PageRequest(token, 20), Token);
            Assert.True(page.Items.Count <= 20);
            seen.AddRange(page.Items.Select(row => row.Id));
            token = page.NextToken;
        }
        while (token is not null);

        Assert.Equal(96, seen.Count);
        Assert.Equal(96, seen.Distinct().Count());
    }

    [Fact]
    public void Everything_that_decides_a_page_belongs_to_its_token()
    {
        const string token = "THE-TOKEN";
        var query = FetchQuery.From("smp_case").OrderBy("smp_title");
        byte[] Scope(string operation = "case.list", string site = "customers", Guid? contact = null, bool isPublic = false, string actor = "application", FetchQuery? of = null, int size = 50, string? filter = "open", string? page = token) =>
            PageTokens.ScopeOf(_world.Call(operation, contact: contact, site: site, input: new PageInput(page, filter), isPublic: isPublic), actor, (of ?? query).Root, size, page);

        var scopes = new[]
        {
            Scope(), Scope("case.other"), Scope(site: "partners"), Scope(contact: Guid.NewGuid()), Scope(isPublic: true), Scope(actor: "mapped"), Scope(of: FetchQuery.From("smp_case").OrderBy("smp_number")),
            Scope(of: FetchQuery.From("smp_case").OrderBy("smp_title", descending: true)), Scope(of: FetchQuery.From("smp_task").OrderBy("smp_title")), Scope(size: 51), Scope(filter: "closed"), Scope(filter: null),
        }.Select(Convert.ToHexString).ToList();

        Assert.Equal(scopes.Count, scopes.Distinct().Count());
        // The token itself is a part of the input and changes with each page.
        Assert.Equal(Scope(), Scope(page: "ANOTHER"));
        Assert.Equal(Scope(), Scope(page: null));
    }

    [Fact]
    public async Task Every_query_names_its_columns()
    {
        var call = _world.Call("case.list");
        await _world.Connection.QueryAsync(call, Everything, call.Definition!.Data, FetchQuery.From("smp_case"), new PageRequest(), Token);
        await _world.Connection.FindAsync(call, Everything, "annotation", Guid.NewGuid(), [], Token);
        await _world.Connection.ExistAsync(call, [("smp_case", RowPredicate.Equal("smp_caseid", _case)), ("account", RowPredicate.Equal("accountid", _account))], Token);
        await _world.Application.FindIdsAsync(_world.Environment, "smp_case", RowPredicate.IsNotNull("smp_title"), 900, DataversePurpose.Pages, Token);
        await _world.Application.FindWithDescendantsAsync(_world.Environment, "account", [_account], 900, DataversePurpose.Pages, Token);
        await _world.Application.QueryAsync(_world.Environment, FetchQuery.From("account"), DataversePurpose.Pages, Token);

        var queries = _world.Dataverse.Requests.Operations.Select(request => request.DecodedAddress).Where(address => address.Contains("fetchXml", StringComparison.Ordinal)).ToList();
        Assert.Equal(7, queries.Count);
        Assert.All(queries, query => Assert.Contains("<attribute name=", query, StringComparison.Ordinal));
        Assert.All(queries, query => Assert.DoesNotContain("all-attributes", query, StringComparison.Ordinal));
        Assert.All(_world.Dataverse.Requests.Operations.Where(request => request.Address.Contains("EntityDefinitions", StringComparison.Ordinal)), request => Assert.Contains("$select=", request.DecodedAddress, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_query_goes_into_a_batch_and_a_huge_one_is_refused()
    {
        var call = _world.Call("case.list");
        RowAccess Access(int ids, int lists) => new RowAccess.Application(RowPredicate.AnyOf(
            [RowPredicate.Equal("smp_accountid", _account), .. Enumerable.Range(0, lists).Select(_ => RowPredicate.In("smp_accountid", [.. Enumerable.Range(0, ids).Select(_ => (object)Guid.NewGuid())]))]));
        Task<CheckedRow?> Find(RowAccess access) => _world.Connection.FindAsync(call, access, "smp_case", _case, ["smp_title"], Token);
        await Find(Everything);
        _world.Dataverse.Requests.Clear();

        Assert.NotNull(await Find(Access(5, 1)));
        Assert.NotNull(await Find(Access(900, 1)));
        Assert.Equal(["GET", "POST"], _world.Dataverse.Requests.All.Select(request => request.Method));
        Assert.Equal("$batch", _world.Dataverse.Requests.All[1].Table);

        _world.Dataverse.Requests.Clear();
        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => Find(Access(901, 1)))).Code);
        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => Find(Access(900, 2)))).Code);
        Assert.Equal(0, _world.Dataverse.Requests.Count);
    }

    [Fact]
    public async Task A_query_over_the_limits_of_Dataverse_is_not_sent()
    {
        var call = _world.Call("case.list");
        RowPredicate Joins(int count) => RowPredicate.AllOf(Enumerable.Range(0, count).Select(i => RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Equal("name", $"{i}"))));
        RowPredicate Conditions(int count) => RowPredicate.AnyOf(Enumerable.Range(0, count).Select(i => RowPredicate.Equal("smp_title", $"{i}")));
        Task<CheckedRow?> Find(RowPredicate where) => _world.Connection.FindAsync(call, new RowAccess.Application(where), "smp_case", _case, ["smp_title"], Token);
        await Find(RowPredicate.Everything);
        _world.Dataverse.Requests.Clear();

        // Each of them is accepted by the fake, which counts like the real service. The question for the ID is one more condition.
        await Find(Joins(15));
        await Find(Conditions(499));
        Assert.Equal(2, _world.Dataverse.Requests.Count);
        Assert.All(_world.Dataverse.Requests.All, request => Assert.Equal(200, request.Status));

        foreach (var where in new[] { Joins(16), Conditions(500) })
        {
            var refused = await Assert.ThrowsAsync<PortaqorException>(() => Find(where));
            Assert.Equal(ErrorCode.Failed, refused.Code);
            Assert.Contains("Nothing was sent", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(2, _world.Dataverse.Requests.Count);
    }

    [Fact]
    public async Task Questions_share_one_request_and_a_broken_answer_is_no_answer()
    {
        var call = _world.Call("case.list");
        (string, RowPredicate)[] questions =
        [
            ("account", RowPredicate.Equal("accountid", _account)),
            ("account", RowPredicate.Equal("accountid", Guid.NewGuid())),
            ("smp_region", RowPredicate.Equal("smp_name", "Coast")),
            ("smp_case", RowPredicate.Nothing),
        ];
        Assert.Equal([true, false, true, false], await _world.Connection.ExistAsync(call, questions, Token));

        Assert.Equal(1, await _world.Dataverse.Requests.CountDuringAsync(() => _world.Connection.ExistAsync(call, questions, Token)));
        foreach (var fault in new[] { Fault.PartialBatch(2), Fault.SwappedBatchParts(), Fault.BrokenJson() })
        {
            _world.Dataverse.Faults.Add(fault, _ => true);
            Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.Connection.ExistAsync(call, questions, Token))).Code);
            _world.Dataverse.Faults.Clear();
        }
    }

    [Fact]
    public async Task Portaqors_own_questions_are_read_to_the_end_or_fail()
    {
        _world.Dataverse.Limits.PageSize = 7;
        for (var i = 0; i < 20; i++) _world.Dataverse.Add("smp_region", new { smp_name = $"R{i}" });
        FetchQuery[] queries = [FetchQuery.From("smp_region").Select("smp_name"), FetchQuery.From("account").Select("name"), FetchQuery.From("contact").Where("firstname", Comparison.In)];

        var answers = await _world.Application.QueryManyAsync(_world.Environment, queries, DataversePurpose.Jobs, Token);
        Assert.Equal([21, 1, 0], answers.Select(answer => answer.Count));
        Assert.Equal(21, answers[0].Select(row => row.Id).Distinct().Count());
        Assert.All(_world.Dataverse.Requests.All.Where(request => !request.DecodedAddress.Contains("Metadata", StringComparison.Ordinal) && request.Parts.All(part => part.Table != "EntityDefinitions")),
            request => Assert.Equal("jobs", request.Caller));

        // The second page fails for good.
        _world.Dataverse.Faults.Add(Fault.Error(400, "0x80040216", "text"), request => request.DecodedAddress.Contains("page=\"2\"", StringComparison.Ordinal));
        await Assert.ThrowsAsync<PortaqorException>(() => _world.Application.QueryManyAsync(_world.Environment, queries, DataversePurpose.Jobs, Token));
        _world.Dataverse.Faults.Clear();
        _world.Dataverse.Faults.Add(Fault.SwappedBatchParts(), _ => true);
        await Assert.ThrowsAsync<PortaqorException>(() => _world.Application.QueryManyAsync(_world.Environment, queries, DataversePurpose.Jobs, Token));
    }

    [Fact]
    public async Task A_hierarchy_is_read_alone_and_completely()
    {
        var d = _world.Dataverse;
        var root = d.Add("account", new { name = "Root" });
        var below = Enumerable.Range(0, 5).Select(i => d.Add("account", new { name = $"B{i}", parentaccountid = root })).ToList();
        var deep = below.Select(id => d.Add("account", new { name = "Deep", parentaccountid = id })).ToList();
        d.Limits.PageSize = 4;

        var found = await _world.Application.FindWithDescendantsAsync(_world.Environment, "account", [root, below[0]], 900, DataversePurpose.Pages, Token);
        Assert.Equal([.. below.Append(root).Concat(deep).Order()], found!.Order());
        Assert.All(d.Requests.For("account"), request => Assert.DoesNotContain("link-entity", request.DecodedAddress, StringComparison.Ordinal));

        Assert.Null(await _world.Application.FindWithDescendantsAsync(_world.Environment, "account", [root], 10, DataversePurpose.Pages, Token));
        Assert.Equal(11, (await _world.Application.FindWithDescendantsAsync(_world.Environment, "account", [root], 11, DataversePurpose.Pages, Token))!.Count);
    }

    [Fact]
    public async Task Ids_are_complete_or_refused()
    {
        for (var i = 0; i < 30; i++) _world.Dataverse.Add("smp_region", new { smp_code = "many" });
        _world.Dataverse.Limits.PageSize = 11;
        var where = RowPredicate.Equal("smp_code", "many");
        Task<IReadOnlyList<Guid>?> Find(int most) => _world.Application.FindIdsAsync(_world.Environment, "smp_region", where, most, DataversePurpose.Pages, Token);

        Assert.Equal(30, (await Find(30))!.Distinct().Count());
        Assert.Null(await Find(29));
        Assert.Null(await Find(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _world.Application.FindIdsAsync(_world.Environment, "smp_region", RowPredicate.Everything, 900, DataversePurpose.Pages, Token));
    }

    [Fact]
    public async Task A_person_has_the_root_roles_of_every_page_once()
    {
        var d = _world.Dataverse;
        var person = Guid.NewGuid();
        var (first, second) = (d.AddRole("Support"), d.AddRole("Lead"));
        var user = d.User("Sam", person, first);
        d.Team("Leads", [user], second, first);

        var roles = await _world.Application.FindRootRolesAsync(_world.Environment, person, Token);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), roles.Order());
        Assert.Empty(await _world.Application.FindRootRolesAsync(_world.Environment, Guid.NewGuid(), Token));
        Assert.All(d.Requests.All, request => Assert.Equal("pages", request.Caller));
    }

    [Fact]
    public async Task The_catalog_knows_columns_and_relationships()
    {
        var table = (await _world.Catalog.FindAsync(_world.Environment, "smp_case", Token))!;

        Assert.Equal(("smp_cases", "smp_caseid", "smp_title"), (table.EntitySet, table.PrimaryKey, table.PrimaryName));
        Assert.Equal(["account", "contact"], table.Columns["smp_customerid"].Targets.Order());
        Assert.Equal("smp_CustomerId_contact", table.Columns["smp_customerid"].NavigationProperties["contact"]);
        Assert.Equal((ColumnKind.Date, ColumnKind.Time, ColumnKind.Choices), (table.Columns["smp_boughton"].Kind, table.Columns["smp_dueat"].Kind, table.Columns["smp_channels"].Kind));
        Assert.Contains(table.Lookups, lookup => lookup is { Table: "smp_task", Column: "smp_caseid", ReferencedTable: "smp_case", CascadesDelete: true });
        Assert.Equal(("smp_case", "smp_tag"), (table.ManyToMany["smp_case_tag"].FirstTable, table.ManyToMany["smp_case_tag"].SecondTable));
        Assert.Equal(["smp_number"], Assert.Single(table.Keys));
        Assert.True(table is { HasVersions: true, IsVirtual: false, TracksChanges: false });

        Assert.Null(await _world.Catalog.FindAsync(_world.Environment, "smp_missing", Token));
        Assert.Null(await _world.Catalog.FindAsync(_world.Environment, "x')/evil", Token));
        // Twenty callers share one question, and later nobody asks.
        _world.Dataverse.Requests.Clear();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _world.Catalog.FindAsync(_world.Environment, "smp_tag", Token).AsTask()));
        await _world.Catalog.FindAsync(_world.Environment, "smp_tag", Token);
        Assert.Equal(1, _world.Dataverse.Requests.Count);
    }

    [Fact]
    public async Task An_outage_of_the_catalog_is_not_remembered()
    {
        _world.Dataverse.Faults.Add(Fault.Raw((int)HttpStatusCode.BadGateway, "<html/>"), _ => true);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.Catalog.FindAsync(_world.Environment, "smp_tag", Token).AsTask())).Code);
        _world.Dataverse.Faults.Clear();
        Assert.NotNull(await _world.Catalog.FindAsync(_world.Environment, "smp_tag", Token));
    }

    internal sealed record PageInput(string? PageToken = null, string? Filter = null);
}
