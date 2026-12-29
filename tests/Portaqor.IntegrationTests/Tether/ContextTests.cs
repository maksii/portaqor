using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.IntegrationTests.Threshold;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;
using Scope = Portaqor.Testing.Scope;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>What a handler gets, with the real permission checks over the fake Dataverse.</summary>
public sealed class ContextTests : IAsyncLifetime
{
    private AccessWorld _world = null!;
    private Guid _north, _south, _ada, _bob, _mine, _second, _foreign, _tag;

    private static CancellationToken Token => AccessWorld.Token;

    private FakeDataverse Dataverse => _world.Dataverse;

    public async ValueTask InitializeAsync() => await StartAsync(null);

    private async Task StartAsync(TimeProvider? time, string? actAs = null)
    {
        _world = await AccessWorld.StartAsync(Register, [new PortalPlan("customers"), new PortalPlan("partners", DataModel.Enhanced, "Enhanced", ActAs: actAs)], time: time);
        _north = Dataverse.Add("account", new { name = "North" });
        _south = Dataverse.Add("account", new { name = "South" });
        _tag = Dataverse.Add("smp_tag", new { smp_name = "Urgent" });
        var roles = _world.Sites.ToDictionary(site => site.Key, site => site.Value.Role("Agent"));
        foreach (var (name, role) in roles)
        {
            var site = _world.Sites[name];
            site.Permission("Cases", "smp_case", Scope.Account, Rights.All, [role], "smp_account_smp_case");
            site.Permission("Tags", "smp_tag", Scope.Global, Rights.All, [role]);
            site.Permission("Accounts", "account", Scope.Contact, Rights.All, [role], "account_primary_contact");
        }

        _ada = Person(_north);
        _bob = Person(_north);
        Dataverse.Update("account", _north, new { primarycontactid = _ada });
        _mine = Dataverse.Add("smp_case", new { smp_title = "mine", smp_accountid = _north, smp_priority = 1 });
        _second = Dataverse.Add("smp_case", new { smp_title = "second", smp_accountid = _north, smp_priority = 2 });
        _foreign = Dataverse.Add("smp_case", new { smp_title = "foreign", smp_accountid = _south, smp_priority = 3 });

        Guid Person(Guid account)
        {
            var contact = _world.Contact(account, "customers", roles["customers"]);
            _world.Sites["partners"].Assign(contact, roles["partners"]);
            _world.Sites["partners"].MapUser(contact);
            return contact;
        }
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<IdInput, None>("case.change").OnRecord("smp_case", input => input.Id, Privilege.Write | Privilege.Delete).Reads("smp_title", "smp_priority").Writes("smp_title", "smp_priority")
            .Lookup("smp_parentcaseid", "smp_case", rule: Rule.Baseline()).Lookup("smp_accountid", "account", rule: Rule.Baseline()).ChangesAccess("smp_accountid")
            .Links("smp_case_case", "smp_case", rule: Rule.Baseline()).Links("smp_case_tag", "smp_tag", rule: Rule.Baseline()).DeletesChildRows()
            .Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
        p.Operation<IdInput, None>("case.read").OnRecord("smp_case", input => input.Id, Privilege.Read).Reads("smp_title").Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
        foreach (var name in new[] { "case.list", "case.others" })
        {
            p.Operation<ListInput, None>(name).OnList("smp_case").Reads("smp_title", "smp_priority", "smp_accountid", "smp_parentcaseid").ReadsFrom("account", "name").Allow(Rule.Baseline())
                .Handle((_, _, _) => throw new NotSupportedException());
        }

        p.Operation<None, None>("case.create").OnCreate("smp_case").Writes("smp_title").Lookup("smp_parentcaseid", "smp_case", rule: Rule.Baseline()).Lookup("smp_accountid", "account", rule: Rule.Baseline())
            .ChangesAccess("smp_accountid").Allow(Rule.Baseline()).Handle((_, _, _) => throw new NotSupportedException());
    }

    private async Task<IRecord> RecordAsync(Guid? id = null, string site = "customers", string operation = "case.change")
    {
        var (call, decision) = await _world.DecideAsync(operation, _ada, new IdInput(id ?? _mine), site);
        Assert.True(decision.IsAllowed, decision.ToString());
        return call.Record;
    }

    private async Task<IRecordList> ListAsync(ListInput? input = null, Guid? contact = null, string site = "customers", string operation = "case.list")
    {
        var (call, decision) = await _world.DecideAsync(operation, contact ?? _ada, input ?? new ListInput(null), site);
        Assert.True(decision.IsAllowed);
        return call.List;
    }

    private async Task<INewRecords> NewAsync(string site = "customers")
    {
        var (call, decision) = await _world.DecideAsync("case.create", _ada, None.Value, site);
        Assert.True(decision.IsAllowed);
        return call.NewRecords;
    }

    private static Task<PortaqorException> DeniedAsync(Func<Task> action) => RefusedAsync(ErrorCode.Denied, action);

    private static async Task<PortaqorException> RefusedAsync(ErrorCode code, Func<Task> action)
    {
        var refused = await Assert.ThrowsAsync<PortaqorException>(action);
        Assert.Equal(code, refused.Code);
        return refused;
    }

    [Theory]
    [InlineData("customers")]
    [InlineData("partners")]
    public async Task An_undeclared_column_is_never_written(string site)
    {
        var record = await RecordAsync(site: site);
        var news = await NewAsync(site);

        // Also beside a declared one, with another case, and as a lookup without a rule.
        foreach (var column in new[] { "smp_note", "Smp_Title", "smp_regionid", "ownerid", "statecode", "smp_accountid@odata.bind" })
        {
            foreach (var value in (object?[])[null, "x"])
            {
                var values = new Dictionary<string, object?> { ["smp_title"] = "changed", [column] = value };
                await Assert.ThrowsAsync<InvalidOperationException>(() => record.UpdateAsync(values, Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() => news.CreateAsync(values, Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() => news.CreateManyAsync([new { smp_title = "y" }, values], Token));
            }
        }

        Assert.Empty(Dataverse.Requests.Writes);
        Assert.Equal("mine", Dataverse.Find("smp_case", _mine)!["smp_title"]);
    }

    /// <summary>With the element of a list, which is all that some overloads differ in.</summary>
    private static string NameOf(Type type) => type.IsGenericType ? $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(NameOf))}>" : type.Name;

    /// <summary>A new member fails here until it has a case.</summary>
    [Theory]
    [InlineData("customers")]
    [InlineData("partners")]
    public async Task No_member_of_a_context_reaches_a_row_that_was_not_checked(string site)
    {
        var isForeign = FetchQuery.From("smp_case").Select("smp_title").Where("smp_caseid", Comparison.Equal, _foreign);
        var anything = TetherWorld.Parse(
            $"<fetch><entity name='smp_case'><attribute name='smp_title'/><filter type='or'><condition attribute='smp_caseid' operator='eq' value='{_foreign}'/><condition attribute='smp_title' operator='not-null'/></filter></entity></fetch>");
        var cases = new Dictionary<string, Func<Task>>
        {
            ["IRecord.Id"] = async () => Assert.Equal(_mine, (await RecordAsync(site: site)).Id),
            ["IRecord.Table"] = async () => Assert.Equal("smp_case", (await RecordAsync(site: site)).Table),
            ["IRecord.Version"] = async () => Assert.Equal(Dataverse.Find("smp_case", _mine)!.ETag, (await RecordAsync(site: site)).Version),
            ["IRecord.ReadAsync(CancellationToken)"] = async () =>
            {
                var record = await RecordAsync(site: site);
                Assert.Equal("mine", (await record.ReadAsync<Title>(Token)).Smp_Title);
                await Assert.ThrowsAsync<InvalidOperationException>(() => record.ReadAsync<Joined>(Token));
            },
            ["IRecord.UpdateAsync(Object, CancellationToken)"] = async () =>
            {
                var record = await RecordAsync(site: site);
                await Assert.ThrowsAsync<InvalidOperationException>(() => record.UpdateAsync(new { smp_caseid = _foreign, smp_title = "taken" }, Token));
                await DeniedAsync(() => record.UpdateAsync(new { smp_parentcaseid = _foreign }, Token));
                await DeniedAsync(() => record.UpdateAsync(new { smp_accountid = _south }, Token));
                await record.UpdateAsync(new { smp_title = "mine 2", smp_parentcaseid = _second }, Token);
            },
            ["IRecord.LinkAsync(String, Guid, CancellationToken)"] = async () =>
            {
                var record = await RecordAsync(site: site);
                await DeniedAsync(() => record.LinkAsync("smp_case_case", _foreign, Token));
                await Assert.ThrowsAsync<InvalidOperationException>(() => record.LinkAsync("smp_case_contact", _ada, Token));
                await record.LinkAsync("smp_case_tag", _tag, Token);
            },
            ["IRecord.UnlinkAsync(String, Guid, CancellationToken)"] = async () =>
            {
                var record = await RecordAsync(site: site);
                await DeniedAsync(() => record.UnlinkAsync("smp_case_case", _foreign, Token));
                await record.UnlinkAsync("smp_case_tag", _tag, Token);
            },
            ["IRecordList.QueryAsync(FetchQuery, PageRequest, CancellationToken)"] = async () =>
            {
                var list = await ListAsync(site: site);
                Assert.Empty((await list.QueryAsync<Row>(isForeign, new PageRequest(), Token)).Items);
                Assert.Equal([_mine, _second], (await list.QueryAsync<Row>(anything, new PageRequest(), Token)).Items.Select(row => row.Id).Order().ToHashSet());
                var token = (await list.QueryAsync<Row>(anything, new PageRequest(Size: 1), Token)).NextToken;
                await RefusedAsync(ErrorCode.Invalid, async () => await (await ListAsync(new ListInput(token), _bob, site)).QueryAsync<Row>(anything, new PageRequest(token, 1), Token));
            },
            ["IRecordList.QueryAllAsync(FetchQuery, CancellationToken)"] = async () =>
            {
                var found = new List<Guid>();
                await foreach (var row in (await ListAsync(site: site)).QueryAllAsync<Row>(anything, Token)) found.Add(row.Id);
                Assert.Equal(2, found.Count);
                Assert.DoesNotContain(_foreign, found);
            },
            ["INewRecords.CreateAsync(Object, CancellationToken)"] = async () =>
            {
                var rows = await NewAsync(site);
                await Assert.ThrowsAsync<InvalidOperationException>(() => rows.CreateAsync(new { smp_caseid = _foreign, smp_accountid = _north }, Token));
                await DeniedAsync(() => rows.CreateAsync(new { smp_title = "new", smp_accountid = _south }, Token));
                await DeniedAsync(() => rows.CreateAsync(new { smp_title = "new", smp_accountid = _north, smp_parentcaseid = _foreign }, Token));
                await rows.CreateAsync(new { smp_title = "new", smp_accountid = _north, smp_parentcaseid = _mine }, Token);
            },
            ["INewRecords.CreateAsync(Guid, Object, CancellationToken)"] = async () =>
            {
                var rows = await NewAsync(site);
                await Assert.ThrowsAsync<InvalidOperationException>(() => rows.CreateAsync(Guid.NewGuid(), new { smp_caseid = _foreign, smp_accountid = _north }, Token));
                await DeniedAsync(() => rows.CreateAsync(_foreign, new { smp_title = "new", smp_accountid = _south }, Token));
                await DeniedAsync(() => rows.CreateAsync(Guid.NewGuid(), new { smp_title = "new", smp_accountid = _north, smp_parentcaseid = _foreign }, Token));
                await RefusedAsync(ErrorCode.Conflict, () => rows.CreateAsync(_foreign, new { smp_title = "new", smp_accountid = _north }, Token));
                var id = Guid.NewGuid();
                Assert.Equal(id, await rows.CreateAsync(id, new { smp_title = "new", smp_accountid = _north }, Token));
            },
            ["INewRecords.CreateManyAsync(IReadOnlyList<RowCreate>, CancellationToken)"] = async () =>
            {
                var rows = await NewAsync(site);
                var result = await rows.CreateManyAsync(
                    [new RowCreate(_foreign, new { smp_title = "new", smp_accountid = _north }), new RowCreate(Guid.NewGuid(), new { smp_title = "new", smp_accountid = _south }), new RowCreate(Guid.NewGuid(), new { smp_title = "new", smp_accountid = _north })], Token);
                Assert.Equal([new(0, "conflict"), new(1, "denied")], result.Failures);
            },
            ["INewRecords.CreateManyAsync(IReadOnlyList<Object>, CancellationToken)"] = async () =>
            {
                var rows = await NewAsync(site);
                await Assert.ThrowsAsync<InvalidOperationException>(() => rows.CreateManyAsync([new { smp_caseid = _foreign }], Token));
                var result = await rows.CreateManyAsync(
                    [new { smp_title = "new", smp_accountid = _south }, new { smp_title = "new", smp_accountid = _north }, new { smp_title = "new", smp_accountid = _north, smp_parentcaseid = _foreign }], Token);
                Assert.Equal([new(0, "denied"), new(2, "denied")], result.Failures);
            },
            // The last one, because the row is gone after it.
            ["IRecord.DeleteAsync(CancellationToken)"] = async () => await (await RecordAsync(site: site)).DeleteAsync(Token),
        };
        var members = new[] { typeof(IRecord), typeof(IRecordList), typeof(INewRecords) }
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Where(member => member is not MethodInfo { IsSpecialName: true })
                .Select(member => $"{type.Name}.{member.Name}{(member is MethodInfo method ? $"({string.Join(", ", method.GetParameters().Select(parameter => NameOf(parameter.ParameterType)))})" : "")}"));
        Assert.Equal(members.Order(StringComparer.Ordinal), cases.Keys.Order(StringComparer.Ordinal));
        var before = Dataverse.Find("smp_case", _foreign)!.ETag;

        foreach (var test in cases.Values) await test();

        Assert.Equal(before, Dataverse.Find("smp_case", _foreign)!.ETag);
        Assert.Null(Dataverse.Find("smp_case", _mine));
        Assert.DoesNotContain(Dataverse.Rows("smp_case"), row => Equals(row["smp_accountid"], new Reference("account", _south)) && row.Id != _foreign);
        Assert.DoesNotContain(Dataverse.Rows("smp_case"), row => Equals(row["smp_parentcaseid"], new Reference("smp_case", _foreign)));
        Assert.Empty(Dataverse.Rows("smp_case_case"));
    }

    [Theory]
    [InlineData("<fetch aggregate='true'><entity name='smp_case'><attribute name='smp_priority' aggregate='sum' alias='x'/></entity></fetch>")]
    [InlineData("<fetch aggregate='true'><entity name='smp_case'><attribute name='smp_priority' groupby='true' alias='x'/></entity></fetch>")]
    [InlineData("<fetch><entity name='smp_case'><attribute name='smp_caseid' aggregate='countcolumn' distinct='true' alias='x'/></entity></fetch>")]
    [InlineData("<fetch><entity name='smp_case'><attribute name='smp_priority' alias='x'/></entity></fetch>")]
    [InlineData("<fetch returntotalrecordcount='true'><entity name='smp_case'><attribute name='smp_title'/></entity></fetch>")]
    [InlineData("<fetch distinct='true'><entity name='smp_case'><attribute name='smp_priority'/></entity></fetch>")]
    [InlineData("<fetch count='5000'><entity name='smp_case'><attribute name='smp_title'/></entity></fetch>")]
    [InlineData("<fetch top='5000'><entity name='smp_case'><attribute name='smp_title'/></entity></fetch>")]
    [InlineData("<fetch page='2'><entity name='smp_case'><attribute name='smp_title'/></entity></fetch>")]
    public async Task A_total_is_refused(string query)
    {
        var list = await ListAsync();
        Dataverse.Requests.Clear();

        await Assert.ThrowsAsync<PortaqorException>(async () => await list.QueryAsync<Row>(TetherWorld.Parse(query), new PageRequest(), Token));

        Assert.Equal(0, Dataverse.Requests.Count);
    }

    // Page tokens ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_page_token_works_for_one_contact_site_operation_filter_and_size_only()
    {
        for (var i = 0; i < 5; i++) Dataverse.Add("smp_case", new { smp_title = $"T{i}", smp_accountid = _north, smp_priority = 9 });
        var query = FetchQuery.From("smp_case").Select("smp_title").OrderBy("smp_priority");
        var first = await (await ListAsync(new ListInput(null, "open"))).QueryAsync<Row>(query, new PageRequest(Size: 2), Token);
        var token = first.NextToken!;

        Task<Page<Row>> Next(string? changed = null, Guid? contact = null, string site = "customers", string operation = "case.list", string filter = "open", int size = 2, FetchQuery? other = null) =>
            Run(ListAsync(new ListInput(changed ?? token, filter), contact, site, operation), other ?? query, new PageRequest(changed ?? token, size));
        static async Task<Page<Row>> Run(Task<IRecordList> list, FetchQuery query, PageRequest page) => await (await list).QueryAsync<Row>(query, page, Token);

        var second = await Next();
        Assert.Empty(second.Items.Select(row => row.Id).Intersect(first.Items.Select(row => row.Id)));
        // It can be used again, for a page that is loaded once more.
        Assert.Equal(second.Items.Select(row => row.Id), (await Next()).Items.Select(row => row.Id));

        await RefusedAsync(ErrorCode.Invalid, () => Next(contact: _bob));
        await RefusedAsync(ErrorCode.Invalid, () => Next(site: "partners"));
        await RefusedAsync(ErrorCode.Invalid, () => Next(operation: "case.others"));
        await RefusedAsync(ErrorCode.Invalid, () => Next(filter: "closed"));
        await RefusedAsync(ErrorCode.Invalid, () => Next(size: 3));
        await RefusedAsync(ErrorCode.Invalid, () => Next(other: query.OrderBy("smp_title")));
        Assert.DoesNotContain(_north.ToString("D"), token, StringComparison.OrdinalIgnoreCase);

        // Every changed character, also a last one with bits that mean nothing, and no error gives the first page.
        for (var i = 0; i < token.Length; i++)
        {
            var changed = token[..i] + (token[i] == 'A' ? 'B' : 'A') + token[(i + 1)..];
            await RefusedAsync(ErrorCode.Invalid, () => Next(changed));
        }

        foreach (var text in new[] { "", " ", "x", "%", token + "A", new string('A', 100_000) }) await RefusedAsync(ErrorCode.Invalid, () => Next(text));
    }

    [Fact]
    public async Task A_page_token_carries_no_right()
    {
        for (var i = 0; i < 5; i++) Dataverse.Add("smp_case", new { smp_title = $"T{i}", smp_accountid = _north });
        var query = FetchQuery.From("smp_case").Select("smp_title");
        var token = (await (await ListAsync()).QueryAsync<Row>(query, new PageRequest(Size: 2), Token)).NextToken!;

        // The contact moves to another company.
        Dataverse.Update("contact", _ada, new { parentcustomerid = new Reference("account", _south) });
        var (call, decision) = await _world.DecideAsync("case.list", _ada, new ListInput(token), maxAge: TimeSpan.Zero);
        Assert.True(decision.IsAllowed);
        var next = await call.List.QueryAsync<Row>(query, new PageRequest(token, 2), Token);

        Assert.All(next.Items, row => Assert.Equal(_foreign, row.Id));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("link")]
    [InlineData("unlink")]
    public async Task Rechecking_permission_cannot_replace_the_version_seen_by_the_handler(string action)
    {
        await _world.DisposeAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await StartAsync(time);
        var record = await RecordAsync();
        Assert.Equal("mine", (await record.ReadAsync<Title>(Token)).Smp_Title);
        Dataverse.Update("smp_case", _mine, new { smp_title = "newer" });
        time.Advance(TimeSpan.FromSeconds(31));

        await RefusedAsync(ErrorCode.Conflict, () => action switch
        {
            "update" => record.UpdateAsync(new { smp_title = "old edit" }, Token),
            "delete" => record.DeleteAsync(Token),
            "link" => record.LinkAsync("smp_case_tag", _tag, Token),
            "unlink" => record.UnlinkAsync("smp_case_tag", _tag, Token),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        });
        Assert.Empty(Dataverse.Requests.Writes);
        Assert.Equal("newer", (await record.ReadAsync<Title>(Token)).Smp_Title);
        await record.UpdateAsync(new { smp_title = "reviewed" }, Token);
        Assert.Equal("reviewed", Dataverse.Find("smp_case", _mine)!["smp_title"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_read_must_use_the_current_mapped_user(bool cached)
    {
        await _world.DisposeAsync();
        await StartAsync(null, "PortalUser");
        var (call, first) = await _world.DecideAsync("case.read", _ada, new IdInput(_mine), "partners");
        var (_, next) = await _world.DecideAsync("case.read", _bob, new IdInput(_mine), "partners");
        var before = Assert.IsType<RowAccess.Mapped>(first.Access);
        var after = Assert.IsType<RowAccess.Mapped>(next.Access);
        Assert.NotEqual(before.User, after.User);
        var record = call.Record;
        if (!cached) await record.ReadAsync<Title>(Token);
        Dataverse.Requests.Clear();
        if (cached) call.Renew(next);
        else Dataverse.Faults.On("smp_case", Fault.ChangedBody(body =>
        {
            call.Renew(next);
            return body;
        }), times: 1);

        Assert.Equal("mine", (await record.ReadAsync<Title>(Token)).Smp_Title);
        Guid[] expected = cached ? [after.User.Id] : [before.User.Id, after.User.Id];
        Assert.Equal(expected, Dataverse.Requests.For("smp_case").Select(request => request.ActingUser));
    }

    [Fact]
    public async Task Closing_the_gate_during_a_record_read_withholds_the_answer()
    {
        var (call, _) = await _world.DecideAsync("case.read", _ada, new IdInput(_mine));
        await call.Record.ReadAsync<Title>(Token);
        Dataverse.Faults.On("smp_case", Fault.ChangedBody(body =>
        {
            call.Gate.Close(new PortaqorException(ErrorCode.Denied, "Access ended."));
            return body;
        }), times: 1);
        await DeniedAsync(() => call.Record.ReadAsync<Title>(Token));
    }

    // Long lists -------------------------------------------------------------------------------------------------------

    private CallState JobList()
    {
        var call = _world.Call("case.list", _ada, new ListInput(null), kind: CallKind.Job);
        call.Allow(Decision.Allowed(call.Authorization, new RowAccess.Application(RowPredicate.Equal("smp_accountid", _north))));
        return call;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_job_discards_a_page_if_its_filter_changed_during_the_read(int changes)
    {
        var call = JobList();
        var reads = 0;
        Dataverse.Faults.On("smp_case", Fault.ChangedBody(body =>
        {
            reads++;
            var narrower = changes == 1 || (changes == 2 && reads == 1);
            var filter = narrower ? RowPredicate.Equal("smp_caseid", _mine) : RowPredicate.Equal("smp_accountid", _north);
            call.Renew(Decision.Allowed(call.Authorization, new RowAccess.Application(filter)));
            return body;
        }), times: 2);

        var page = call.List.QueryAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token);
        if (changes == 2) await RefusedAsync(ErrorCode.Unavailable, () => page);
        else if (changes == 1) Assert.Equal(_mine, Assert.Single((await page).Items).Id);
        else Assert.Equal(2, (await page).Items.Count);
        Assert.Equal(changes == 0 ? 1 : 2, reads);
    }

    [Fact]
    public async Task A_new_mapped_user_requires_a_fresh_read_even_for_the_same_filter()
    {
        await _world.DisposeAsync();
        await StartAsync(null, "PortalUser");
        var (call, first) = await _world.DecideAsync("case.list", _ada, new ListInput(null), "partners");
        var (_, next) = await _world.DecideAsync("case.list", _bob, new ListInput(null), "partners");
        var before = Assert.IsType<RowAccess.Mapped>(first.Access);
        var after = Assert.IsType<RowAccess.Mapped>(next.Access);
        Assert.Equal(before.Where.Key, after.Where.Key);
        Assert.NotEqual(before.User, after.User);
        Dataverse.Requests.Clear();
        Dataverse.Faults.On("smp_case", Fault.ChangedBody(body =>
        {
            call.Renew(next);
            return body;
        }), times: 1);

        await call.List.QueryAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token);
        Assert.Equal([before.User.Id, after.User.Id], Dataverse.Requests.For("smp_case").Select(request => request.ActingUser));
    }

    [Fact]
    public async Task A_job_waits_for_a_held_gate_before_returning_a_page()
    {
        var call = JobList();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dataverse.Faults.On("smp_case", Fault.ChangedBody(body =>
        {
            call.Gate.Hold();
            call.Gate.Check = () => { checking.TrySetResult(); return null; };
            return body;
        }), times: 1);

        var page = call.List.QueryAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token);
        await Task.WhenAny(page, checking.Task).WaitAsync(Token);
        var waiting = !page.IsCompleted;
        call.Gate.Open();
        Assert.Equal(2, (await page).Items.Count);
        Assert.True(waiting);
    }

    [Fact]
    public async Task A_job_cannot_continue_a_buffered_page_after_access_changed()
    {
        var call = JobList();
        var rows = call.List.QueryAllAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), Token);
        await using var iterator = rows.GetAsyncEnumerator(Token);
        Assert.True(await iterator.MoveNextAsync());
        call.Renew(Decision.Allowed(call.Authorization, new RowAccess.Application(RowPredicate.Equal("smp_accountid", _south))));
        await RefusedAsync(ErrorCode.Unavailable, () => iterator.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task A_long_list_is_decided_again_and_ends_with_the_right()
    {
        await _world.DisposeAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await StartAsync(time);
        for (var i = 0; i < 1200; i++) Dataverse.Add("smp_case", new { smp_title = $"T{i}", smp_accountid = _north });
        var list = await ListAsync();
        var found = 0;

        var refused = await DeniedAsync(async () =>
        {
            await foreach (var row in list.QueryAllAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), Token))
            {
                found++;
                if (found == 100)
                {
                    // Within the first page, which took a while to handle. A second page would still have been read within 30 seconds.
                    Dataverse.Update("contact", _ada, new { statecode = 1 });
                    time.Advance(TimeSpan.FromSeconds(31));
                }
            }
        });

        Assert.Equal(500, found);
        Assert.NotNull(refused);
    }

    [Fact]
    public async Task A_long_list_that_starts_late_is_decided_again_first()
    {
        await _world.DisposeAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await StartAsync(time);
        Dataverse.Add("smp_case", new { smp_title = "T", smp_accountid = _north });
        var list = await ListAsync();
        // The handler did something else first.
        Dataverse.Update("contact", _ada, new { statecode = 1 });
        time.Advance(TimeSpan.FromSeconds(31));
        var found = 0;

        await DeniedAsync(async () =>
        {
            await foreach (var row in list.QueryAllAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), Token)) found++;
        });

        Assert.Equal(0, found);
    }

    // Requests ---------------------------------------------------------------------------------------------------------

    /// <summary>Everything about the contact is known. Exact numbers, so that a new request is noticed.</summary>
    [Theory]
    [InlineData("customers")]
    [InlineData("partners")]
    [InlineData("partners", "PortalUser")]
    public async Task Each_kind_of_work_costs_a_known_number_of_requests(string site, string? actAs = null)
    {
        if (actAs is not null)
        {
            await _world.DisposeAsync();
            await StartAsync(null, actAs);
        }

        // As the user of the contact, a decision that asks for more than Read costs one request more: what Dataverse lets the user do with the row.
        var rights = actAs is null ? 0 : 1;
        var third = Dataverse.Add("smp_case", new { smp_title = "third", smp_accountid = _north });
        await RecordAsync(site: site);
        await (await RecordAsync(site: site)).UpdateAsync(new { smp_title = "warm", smp_parentcaseid = _second }, Token);
        await (await RecordAsync(site: site)).UnlinkAsync("smp_case_tag", _tag, Token);
        await (await ListAsync(site: site)).QueryAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token);
        await (await NewAsync(site)).CreateAsync(new { smp_title = "warm", smp_accountid = _north }, Token);

        await CountAsync("decide about a row", 1 + rights, () => RecordAsync(site: site));
        await CountAsync("read", 1, async () => await (await RecordAsync(site: site, operation: "case.read")).ReadAsync<Title>(Token));
        await CountAsync("decide about a list", 0, () => ListAsync(site: site));
        await CountAsync("list", 1, async () => await (await ListAsync(site: site)).QueryAsync<Row>(FetchQuery.From("smp_case").Select("smp_title"), new PageRequest(), Token));
        await CountAsync("update", 2 + rights, async () => await (await RecordAsync(site: site)).UpdateAsync(new { smp_title = "x" }, Token));
        await CountAsync("update with a link", 3 + rights, async () => await (await RecordAsync(site: site)).UpdateAsync(new { smp_parentcaseid = third }, Token));
        await CountAsync("unlink", 3 + rights, async () => await (await RecordAsync(_second, site)).UnlinkAsync("smp_case_tag", _tag, Token));
        await CountAsync("create", 2, async () => await (await NewAsync(site)).CreateAsync(new { smp_title = "x", smp_accountid = _north }, Token));
        await CountAsync("create many", 2, async () => await (await NewAsync(site)).CreateManyAsync([.. Enumerable.Range(0, 50).Select(i => new { smp_title = $"{i}", smp_accountid = _north })], Token));
        await CountAsync("delete", 2 + rights, async () => await (await RecordAsync(site: site)).DeleteAsync(Token));

        async Task CountAsync(string what, int expected, Func<Task> work)
        {
            var count = await Dataverse.Requests.CountDuringAsync(work);
            Assert.True(expected == count, $"{what}: {count} and not {expected}: {string.Join(", ", Dataverse.Requests.All.TakeLast(count).Select(request => $"{request.Method} {request.Table}"))}");
        }
    }

    internal sealed record IdInput(Guid Id);

    internal sealed record ListInput(string? PageToken, string? Filter = null);

    internal sealed record Title(string? Smp_Title);

    internal sealed record Joined([property: JsonPropertyName("smp_accountid@label")] string? Account);
}
