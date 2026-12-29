using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Writing through the contexts of a handler, with checks that only allow or refuse.</summary>
public sealed class WriteTests : IAsyncLifetime
{
    private TetherWorld _world = null!;
    private Guid _account, _other, _case;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FakeDataverse Dataverse => _world.Dataverse;

    public async ValueTask InitializeAsync()
    {
        var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Table("smp_Plain", t => t.WithoutBulkMessages().Text("smp_Code").Key("smp_CodeKey", "smp_code"), name: "smp_Name");
        dataverse.Table("smp_Reading", t => t.OfKind("Elastic").Text("smp_Code").Key("smp_CodeKey", "smp_code"), name: "smp_Name");
        dataverse.Role("Portaqor").Grant(Rights.All, "smp_plain", "smp_reading");
        _world = await TetherWorld.StartAsync(p =>
        {
            p.Operation<None, None>("case.update").OnRecord("smp_case", _ => _case, Privilege.Write | Privilege.Delete).Reads("smp_title", "smp_number", "smp_kind")
                .Writes("smp_title", "smp_number", "smp_kind", "smp_description", "smp_priority", "smp_cost", "smp_urgent", "smp_channels", "smp_dueat", "smp_boughton")
                .Lookup("smp_accountid", "account", rule: Rule.SignedIn()).Lookup("smp_customerid", "contact", rule: Rule.SignedIn()).Links("smp_case_tag", "smp_tag", rule: Rule.SignedIn())
                .DeletesChildRows().Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("case.read").OnRecord("smp_case", _ => _case, Privilege.Read).Reads("smp_title").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("case.create").OnCreate("smp_case").Writes("smp_title", "smp_number").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("plain.create").OnCreate("smp_plain").Writes("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("reading.create").OnCreate("smp_reading").Writes("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
        }, dataverse);
        _account = Dataverse.Add("account", new { name = "North" });
        _other = Dataverse.Add("account", new { name = "South" });
        _case = Dataverse.Add("smp_case", new { smp_title = "Pump", smp_number = "C-1", smp_kind = 1, smp_accountid = _account });
        foreach (var table in new[] { "smp_case", "account", "contact", "smp_tag", "smp_plain", "smp_reading", "smp_task" }) await _world.Catalog.FindAsync(_world.Environment, table, Token);
        Dataverse.Requests.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        // Whatever a test did: no change without a version, and on every write the reference of the call and nothing about a person.
        foreach (var write in Dataverse.Requests.Writes.Where(request => request.Table is not ("$batch" or "WhoAmI")))
        {
            if (write.Method is "PATCH" or "DELETE") Assert.True(write.Headers.ContainsKey("If-Match"), write.ToString());
            Assert.Contains("tag=TEST-REFERENCE", write.Address, StringComparison.Ordinal);
        }

        await _world.DisposeAsync();
        await Dataverse.DisposeAsync();
    }

    /// <summary>A call whose row was checked.</summary>
    private async Task<CallState> RecordCallAsync(string operation = "case.update", RowAccess? access = null, Guid? contact = null, bool readOnly = false)
    {
        access ??= new RowAccess.Application(RowPredicate.Everything);
        _world.Access.Access = access;
        var call = _world.Call(operation, contact: contact, readOnly: readOnly, site: "customers");
        var row = await _world.Connection.FindAsync(call, access, "smp_case", _case, [.. call.Definition!.Data.Reads, .. call.Definition.Data.Lookups.Select(lookup => lookup.Name)], Token);
        call.Allow(Decision.Allowed(new AuthorizationInfo("test", []), access, row));
        Dataverse.Requests.Clear();
        return call;
    }

    // Update -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_update_writes_every_kind_of_column_and_returns_the_new_version_with_one_request()
    {
        var call = await RecordCallAsync();
        var contact = Dataverse.Add("contact", new { lastname = "Example" });
        var old = call.Record.Version;

        Assert.Equal(1, await Dataverse.Requests.CountDuringAsync(async () =>
        {
            await call.Record.UpdateAsync(new Dictionary<string, object?>
            {
                ["smp_title"] = "New <\"title\"> 雪", ["smp_kind"] = Kind.Return, ["smp_description"] = null, ["smp_priority"] = 7, ["smp_cost"] = 1.25m, ["smp_urgent"] = true,
                ["smp_channels"] = (int[])[1, 3], ["smp_dueat"] = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(2)), ["smp_boughton"] = new DateOnly(2026, 2, 3),
                ["smp_accountid"] = _other, ["smp_customerid"] = new RowReference("contact", contact),
            }, Token);
            var read = await call.Record.ReadAsync<CaseRow>(Token);
            Assert.Equal(("New <\"title\"> 雪", "Return", _other), (read.Smp_Title, read.KindLabel, read.Smp_AccountId));
        }));

        var row = Dataverse.Find("smp_case", _case)!;
        Assert.Equal((7, 1.25m, true), (row["smp_priority"], row["smp_cost"], row["smp_urgent"]));
        Assert.Equal(new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc), row["smp_dueat"]);
        Assert.Equal(new DateOnly(2026, 2, 3), row["smp_boughton"]);
        Assert.Equal([1, 3], (int[])row["smp_channels"]!);
        Assert.Equal(new Reference("contact", contact), row["smp_customerid"]);
        Assert.NotEqual(old, call.Record.Version);
        Assert.Equal(row.ETag, call.Record.Version);
        Assert.Equal(("smp_case", _case), (_world.Access.Changes[^1].Table, _world.Access.Changes[^1].Id));
        Assert.Contains("smp_accountid", _world.Access.Changes[^1].Names!, StringComparison.Ordinal);

        // The next one uses the new version, and a lookup can be cleared.
        await call.Record.UpdateAsync(new { smp_accountid = (Guid?)null, smp_customerid = (Guid?)null }, Token);
        Assert.Null(Dataverse.Find("smp_case", _case)!["smp_accountid"]);
        Assert.Null(Dataverse.Find("smp_case", _case)!["smp_customerid"]);
    }

    [Fact]
    public async Task A_change_or_deletion_in_between_is_noticed_and_nothing_is_written()
    {
        var call = await RecordCallAsync();
        Dataverse.Update("smp_case", _case, new { smp_number = "C-2" });

        var refused = await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UpdateAsync(new { smp_title = "Mine" }, Token));
        Assert.Equal(ErrorCode.Conflict, refused.Code);
        Assert.Equal("Pump", Dataverse.Find("smp_case", _case)!["smp_title"]);
        Assert.False(call.Effects.Possible);
        // The same attempt again is still a conflict. Only reading brings the new version.
        await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UpdateAsync(new { smp_title = "Mine" }, Token));
        Assert.Equal("C-2", (await call.Record.ReadAsync<CaseRow>(Token)).Smp_Number);
        await call.Record.UpdateAsync(new { smp_title = "Mine" }, Token);
        Assert.Equal("Mine", Dataverse.Find("smp_case", _case)!["smp_title"]);

        Dataverse.Delete("smp_case", _case);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UpdateAsync(new { smp_title = "Ghost" }, Token))).Code);
        Assert.Null(Dataverse.Find("smp_case", _case));
    }

    [Theory]
    [InlineData("smp_priority", "text")]
    [InlineData("smp_title", 5)]
    [InlineData("smp_urgent", "true")]
    [InlineData("smp_dueat", "2026-01-01")]
    [InlineData("smp_accountid", "not a guid")]
    [InlineData("smp_nothing", "x")]
    [InlineData("smp_caseid", "x")]
    [InlineData("smp_customerid", "ambiguous")]
    [InlineData("smp_accountid", "wrong table")]
    public async Task A_value_that_does_not_fit_its_column_is_not_sent(string column, object value)
    {
        var call = await RecordCallAsync();
        value = value switch { "ambiguous" => _account, "wrong table" => new RowReference("contact", _account), _ => value };

        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.UpdateAsync(new Dictionary<string, object?> { [column] = value }, Token));

        Assert.Empty(Dataverse.Requests.Writes);
        // Nobody can create other rows through a value.
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.UpdateAsync(new Dictionary<string, object?> { ["smp_case_smp_task"] = new[] { new { smp_name = "x" } } }, Token));
    }

    [Fact]
    public async Task A_record_gives_no_more_than_the_registration_names()
    {
        var call = await RecordCallAsync("case.read");

        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.UpdateAsync(new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.DeleteAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.LinkAsync("smp_case_tag", Guid.NewGuid(), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.NewRecords.CreateAsync(new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.ReadAsync<CaseRow>(Token));
        Assert.Equal(0, Dataverse.Requests.Count);

        // The version and the ID need no declaration.
        var read = await call.Record.ReadAsync<Heading>(Token);
        Assert.Equal((_case, "Pump", call.Record.Version), (read.Id, read.Smp_Title, read.Version));
        Assert.Equal(0, Dataverse.Requests.Count);
        // A later read asks again, so that a long job sees changes.
        Dataverse.Update("smp_case", _case, new { smp_title = "Later" });
        Assert.Equal("Later", (await call.Record.ReadAsync<Heading>(Token)).Smp_Title);
        Assert.Equal(1, Dataverse.Requests.Count);
    }

    [Fact]
    public async Task A_read_only_operation_writes_nothing()
    {
        var call = await RecordCallAsync(readOnly: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.UpdateAsync(new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.Record.DeleteAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.AsApplication("test").UpdateAsync("smp_case", _case, new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.AsApplication("test").GetTokenAsync(Token));
        Assert.Empty(Dataverse.Requests.Writes);
    }

    [Fact]
    public async Task An_access_check_can_read_but_cannot_write_or_obtain_a_token_even_on_a_command()
    {
        var call = await RecordCallAsync();
        var check = call.ForCheck().AsApplication("check case ownership");
        Assert.NotNull(await check.ReadAsync("smp_case", _case, ["smp_title"], Token));

        await Assert.ThrowsAsync<InvalidOperationException>(() => check.GetTokenAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => check.UpdateAsync("smp_case", _case, new { smp_title = "changed" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => check.CreateManyAsync("smp_plain", [new { smp_code = "one" }], Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => check.ExecuteAsync<None>("smp_CloseCase", null, Token));
        Assert.Empty(Dataverse.Requests.Writes);
        Assert.False(call.Effects.Possible);

        await call.AsApplication("update the related account").UpdateAsync("account", _account, new { name = "North 2" }, Token);
        Assert.True(call.Effects.Possible);
        Assert.Equal("North 2", Dataverse.Find("account", _account)!["name"]);
    }

    [Fact]
    public async Task A_deletion_deletes_the_checked_version_and_is_remembered()
    {
        var call = await RecordCallAsync();
        Dataverse.Update("smp_case", _case, new { smp_number = "C-9" });
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.DeleteAsync(Token))).Code);
        Assert.False(call.RecordDeleted);
        // Even when the checked row was never read, another delete needs a deliberate refresh first.
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.DeleteAsync(Token))).Code);
        Assert.Equal("C-9", (await call.Record.ReadAsync<CaseRow>(Token)).Smp_Number);
        Assert.Equal(Dataverse.Find("smp_case", _case)!.ETag, call.Record.Version);

        call = await RecordCallAsync();
        await call.Record.DeleteAsync(Token);
        Assert.Null(Dataverse.Find("smp_case", _case));
        Assert.True(call.RecordDeleted);
        Assert.Equal(("smp_case", _case, null), _world.Access.Changes[^1]);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.ReadAsync<CaseRow>(Token))).Code);
    }

    [Fact]
    public async Task Links_are_made_and_removed()
    {
        var call = await RecordCallAsync();
        var tag = Dataverse.Add("smp_tag", new { smp_name = "Urgent" });

        Dataverse.Faults.Next(Fault.VersionConflict());
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => call.Record.LinkAsync("smp_case_tag", tag, Token));
        Assert.Equal(ErrorCode.Conflict, refused.Code);
        Assert.Equal(412, Assert.Single(Dataverse.Requests.Writes).Status);
        Assert.False(await IsLinkedAsync());
        Assert.False(call.Effects.Possible);
        Assert.Empty(_world.Access.Changes);

        await call.Record.LinkAsync("smp_case_tag", tag, Token);
        // The link exists, which is all that was asked for.
        Dataverse.Faults.Next(Fault.Error(412, "0x80040237", "A duplicate key was found."));
        await call.Record.LinkAsync("smp_case_tag", tag, Token);
        await call.Record.LinkAsync("smp_case_tag", tag, Token);
        Assert.Equal("smp_case_tag", _world.Access.Changes[^1].Names);
        var question = FetchQuery.From("smp_case").Select("smp_title");
        async Task<bool> IsLinkedAsync() => (await _world.Connection.ExistAsync(call,
            [("smp_case", RowPredicate.Related("smp_tag", "smp_tagid", "smp_caseid", RowPredicate.Equal("smp_tagid", tag), new Intersect("smp_case_tag", "smp_caseid", "smp_tagid")))], Token))[0];
        Assert.True(await IsLinkedAsync());

        await call.Record.UnlinkAsync("smp_case_tag", tag, Token);
        Assert.False(await IsLinkedAsync());
    }

    [Fact]
    public async Task Removing_a_link_that_does_not_exist_succeeds()
    {
        var call = await RecordCallAsync();
        var tag = Dataverse.Add("smp_tag", new { smp_name = "Urgent" });
        var missing = Fault.Error(404, "0x80040217", "The link does not exist.");

        // Both answers that Dataverse can have for it.
        await call.Record.UnlinkAsync("smp_case_tag", tag, Token);
        Dataverse.Faults.Next(missing);
        await call.Record.UnlinkAsync("smp_case_tag", tag, Token);
        Dataverse.Delete("smp_tag", tag);
        await call.Record.UnlinkAsync("smp_case_tag", tag, Token);

        // The same answer about a link that is there, for example to somebody who may not see one of the rows, stays a failure.
        tag = Dataverse.Add("smp_tag", new { smp_name = "Late" });
        await call.Record.LinkAsync("smp_case_tag", tag, Token);
        Dataverse.Faults.Next(missing);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UnlinkAsync("smp_case_tag", tag, Token))).Code);
        Dataverse.Faults.Next(Fault.Error(403, "0x80042f09", "Principal lacks prvAppendTo."));
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UnlinkAsync("smp_case_tag", tag, Token))).Code);
        // So does a row that does not exist itself.
        var application = call.AsApplication("test");
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => application.UnlinkAsync(new("smp_case", Guid.NewGuid()), "smp_case_tag", new("smp_tag", tag), Token))).Code);
    }

    // Create -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_create_is_sent_once_and_verified_when_its_answer_is_lost()
    {
        // Done, but nobody heard the answer.
        var call = _world.Call("case.create");
        Dataverse.Faults.Next(Fault.DropAfterwards());
        var id = await call.NewRecords.CreateAsync(new { smp_title = "Lost answer" }, Token);
        Assert.NotNull(Dataverse.Find("smp_case", id));
        Assert.Single(Dataverse.Requests.Writes);
        Assert.True(call.Effects.Possible);

        // Not done, and nobody can know that it will not be done a moment later.
        Dataverse.Requests.Clear();
        call = _world.Call("case.create");
        Dataverse.Faults.Next(Fault.DropBefore());
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => call.NewRecords.CreateAsync(new { smp_title = "Lost" }, Token))).Code);
        Assert.Single(Dataverse.Requests.Writes);
        Assert.True(call.Effects.Possible);
        Assert.Contains(_world.Access.Changes, change => change is { Table: "smp_case", Names: null });

        // Refused because of the load: Dataverse says itself that nothing was done.
        Dataverse.Requests.Clear();
        call = _world.Call("case.create");
        Dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(1)));
        id = await call.NewRecords.CreateAsync(new { smp_title = "Again" }, Token);
        Assert.NotNull(Dataverse.Find("smp_case", id));
        Assert.Equal([429, 204], Dataverse.Requests.Writes.Select(request => request.Status));

        // An existing key is an answer that nothing was done.
        call = _world.Call("case.create");
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => call.NewRecords.CreateAsync(new { smp_number = "C-1" }, Token))).Code);
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData(502, "<html/>", "text/html", true)]
    [InlineData(503, "<html/>", "text/html", true)]
    [InlineData(500, "{\"error\":{\"code\":\"0x80040216\",\"message\":\"x\"}}", "application/json", true)]
    [InlineData(400, "{\"error\":{\"code\":\"0x80040216\",\"message\":\"x\"}}", "application/json", false)]
    [InlineData(403, "", "text/html", false)]
    public async Task An_update_with_an_unclear_answer_is_never_sent_again(int status, string body, string type, bool isPossible)
    {
        var call = await RecordCallAsync();
        Dataverse.Faults.Add(Fault.Raw(status, body, type), _ => true);

        await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UpdateAsync(new { smp_title = "x" }, Token));

        Assert.Single(Dataverse.Requests.Writes);
        Assert.Equal(isPossible, call.Effects.Possible);
    }

    [Theory]
    [InlineData("case.create", "smp_case", "smp_number", 3, true)]
    [InlineData("plain.create", "smp_plain", "smp_code", 3, false)]
    public async Task Many_rows_use_bulk_messages_where_the_table_has_them(string operation, string table, string column, int messages, bool hasBulk)
    {
        var call = _world.Call(operation);
        var rows = Enumerable.Range(0, 250).Select(i => (object)new Dictionary<string, object?> { [column] = $"N-{i}" }).ToList();

        var result = await call.NewRecords.CreateManyAsync(rows, Token);

        Assert.Empty(result.Failures);
        Assert.Equal(250, result.Ids.Distinct().Count());
        for (var i = 0; i < 250; i++) Assert.Equal($"N-{i}", Dataverse.Find(table, result.Ids[i]!.Value)![column]);
        var requests = Dataverse.Requests.All;
        if (hasBulk)
        {
            Assert.Equal(messages, requests.Count);
            Assert.All(requests, request => Assert.Contains("CreateMultiple", request.Address, StringComparison.Ordinal));
            return;
        }

        // At first nobody knows that the message is missing. Later it is not tried again.
        Assert.Equal(messages, requests.Count(request => request.Table == "$batch"));
        Assert.InRange(requests.Count(request => request.Address.Contains("CreateMultiple", StringComparison.Ordinal)), 1, 3);
        Dataverse.Requests.Clear();
        await call.NewRecords.CreateManyAsync([new { smp_code = "Z-1" }, new { smp_code = "Z-2" }], Token);
        Assert.Equal("$batch", Assert.Single(Dataverse.Requests.All).Table);
    }

    [Fact]
    public async Task One_bad_row_of_many_does_not_stop_the_others()
    {
        foreach (var number in new[] { "N-10", "N-120" }) Dataverse.Add("smp_case", new { smp_number = number });
        var call = _world.Call("case.create");
        _world.Access.Allows = row => row is not IReadOnlyDictionary<string, object?> values || !Equals(values.GetValueOrDefault("smp_number"), "N-7");
        var rows = Enumerable.Range(0, 220).Select(i => (object)new { smp_number = $"N-{i}" }).ToList();

        var result = await call.NewRecords.CreateManyAsync(rows, Token);

        Assert.Equal([new(7, "denied"), new(10, "conflict"), new(120, "conflict")], result.Failures);
        Assert.Equal([7, 10, 120], result.Ids.Index().Where(item => item.Item is null).Select(item => item.Index));
        Assert.Equal(219, Dataverse.Rows("smp_case").Count(row => ((string?)row["smp_number"])?.StartsWith("N-", StringComparison.Ordinal) == true));
        // The third message had no bad row.
        Assert.Equal(2, Dataverse.Requests.All.Count(request => request.Table == "$batch"));
    }

    /// <summary>Microsoft: elastic tables have no transactions, so a bulk message can store some rows and still be an error.</summary>
    [Fact]
    public async Task Rows_that_an_elastic_table_kept_from_a_refused_bulk_message_count_as_created()
    {
        List<Guid> kept = [];
        Dataverse.Faults.Add(Fault.Error(400, "0x80040203", "One row is bad."), request =>
        {
            if (!request.Address.Contains("CreateMultiple", StringComparison.Ordinal)) return false;
            foreach (var row in System.Text.Json.Nodes.JsonNode.Parse(request.Body!)!["Targets"]!.AsArray().Take(2))
            {
                kept.Add(Guid.Parse((string)row!["smp_readingid"]!));
                Dataverse.Add("smp_reading", kept[^1], new { smp_code = (string)row["smp_code"]! });
            }

            return true;
        }, 1);
        Dataverse.Add("smp_reading", new { smp_code = "N-2" });

        var result = await _world.Call("reading.create").NewRecords.CreateManyAsync([.. Enumerable.Range(0, 4).Select(i => (object)new { smp_code = $"N-{i}" })], Token);

        Assert.Equal([new(2, "conflict")], result.Failures);
        Assert.Equal(kept, result.Ids.Take(2).Select(id => id!.Value));
        Assert.Equal(4, Dataverse.Rows("smp_reading").Count);
    }

    /// <summary>After a refused bulk message nobody could tell a row of this call from one of somebody else.</summary>
    [Fact]
    public async Task Rows_with_chosen_ids_get_an_answer_each_from_an_elastic_table()
    {
        var foreign = Guid.NewGuid();
        // It comes after the question whether the IDs are free.
        Dataverse.Faults.Add(Fault.Delay(TimeSpan.Zero), request =>
        {
            if (request.Table != "$batch" || request.Parts.All(part => part.Method != "POST")) return false;
            Dataverse.Add("smp_reading", foreign, new { smp_code = "foreign" });
            return true;
        }, 1);
        RowCreate[] rows = [new(Guid.NewGuid(), new { smp_code = "N-0" }), new(foreign, new { smp_code = "N-1" }), new(Guid.NewGuid(), new { smp_code = "N-2" })];

        var result = await _world.Call("reading.create").NewRecords.CreateManyAsync(rows, Token);

        Assert.Equal([new(1, "conflict")], result.Failures);
        Assert.Equal([rows[0].Id, null, rows[2].Id], result.Ids);
        Assert.Equal("foreign", Dataverse.Find("smp_reading", foreign)!["smp_code"]);
        Assert.DoesNotContain(Dataverse.Requests.All, request => request.Address.Contains("CreateMultiple", StringComparison.Ordinal));
    }

    /// <summary>The result of the call has a code only, so the reason is in the log, once, however many rows it hit.</summary>
    [Fact]
    public async Task Why_rows_of_many_were_refused_is_in_the_log()
    {
        var call = _world.Call("case.create");
        _world.Access.Allows = row => row is not IReadOnlyDictionary<string, object?> values || values.GetValueOrDefault("smp_number") is not ("N-1" or "N-3");

        await call.NewRecords.CreateManyAsync([.. Enumerable.Range(0, 5).Select(i => new { smp_number = $"N-{i}" })], Token);

        var line = Assert.Single(_world.Logs.ToString()!.Split('\n'), line => line.Contains("were refused", StringComparison.Ordinal));
        Assert.Contains("Warning Portaqor.Handler: 2 of 5 new rows of smp_case were refused (denied): ", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bulk_message_without_an_answer_is_verified_and_an_outage_is_no_failure_of_rows()
    {
        var rows = Enumerable.Range(0, 30).Select(i => (object)new { smp_number = $"N-{i}" }).ToList();
        Dataverse.Faults.Next(Fault.DropAfterwards());
        var result = await _world.Call("case.create").NewRecords.CreateManyAsync(rows, Token);
        Assert.Empty(result.Failures);
        Assert.Single(Dataverse.Requests.Writes);

        Dataverse.Faults.Add(Fault.DropBefore(), _ => true);
        var call = _world.Call("case.create");
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => call.NewRecords.CreateManyAsync(rows, Token))).Code);
        Assert.True(call.Effects.Possible);
    }

    [Fact]
    public async Task Every_write_carries_the_reference_of_the_call_and_nothing_about_a_person()
    {
        // A name that cannot be a part of an ID by chance.
        var contact = Dataverse.Add("contact", new { firstname = "Greta", lastname = "Example", emailaddress1 = "greta@example.com" });
        var call = await RecordCallAsync(contact: contact);
        await call.Record.UpdateAsync(new { smp_title = "Single" }, Token);
        await call.Record.LinkAsync("smp_case_tag", Dataverse.Add("smp_tag", new { smp_name = "x" }), Token);
        await call.Record.DeleteAsync(Token);
        // One bulk message, and one that falls apart into the parts of a batch.
        var rows = Enumerable.Range(0, 3).Select(i => (object)new { smp_number = $"T-{i}" }).ToList();
        await _world.Call("case.create", contact: contact).NewRecords.CreateManyAsync(rows, Token);
        await _world.Call("case.create", contact: contact).NewRecords.CreateManyAsync([.. rows, new { smp_number = "T-3" }], Token);
        var sent = Dataverse.Requests.All.ToList();

        var writes = sent.SelectMany(request => request.Table == "$batch" ? request.Parts : [request]).Where(request => request.Method != "GET").ToList();
        // Update, link, delete, two bulk messages and four parts.
        Assert.Equal(9, writes.Count);
        Assert.Equal(2, writes.Count(request => request.Address.Contains("CreateMultiple", StringComparison.Ordinal)));
        Assert.Equal(4, sent.Single(request => request.Table == "$batch").Parts.Count);
        foreach (var write in writes)
        {
            Assert.Equal("TEST-REFERENCE", Assert.Single(QueryHelpers.ParseQuery(write.Address[write.Address.IndexOf('?', StringComparison.Ordinal)..])["tag"]));
            var outside = write.DecodedAddress + string.Join('\n', write.Headers.Select(header => header.Value));
            foreach (var personal in new[] { contact.ToString("D"), contact.ToString("N"), "Greta", "Example", "greta@" }) Assert.DoesNotContain(personal, outside, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Without checks ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Unrestricted_access_needs_a_reason_and_is_logged()
    {
        var contact = Guid.NewGuid();
        var call = _world.Call("case.create", contact: contact);
        Assert.Throws<ArgumentException>(() => call.AsApplication(" "));

        await call.AsApplication("Looks up the tariff").ReadAsync("account", _account, ["name"], Token);

        var entry = Assert.Single(_world.Logs.Entries, entry => entry.Contains("Looks up the tariff", StringComparison.Ordinal));
        Assert.Contains("operation case.create", entry, StringComparison.Ordinal);
        Assert.Contains($"contact:{contact:D}", entry, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_application_reads_and_writes_any_table()
    {
        var call = _world.Call();
        var dataverse = call.AsApplication("test");
        Assert.Equal(new Uri(Dataverse.Url.GetLeftPart(UriPartial.Authority)), dataverse.Url);
        Assert.Equal(Dataverse.Url.Authority, dataverse.Url.Authority);

        var id = await dataverse.CreateAsync("smp_region", new { smp_name = "Coast", smp_code = "1" }, Token);
        await dataverse.UpdateAsync("smp_region", id, new { smp_code = "2" }, Token);
        var row = await dataverse.ReadAsync("smp_region", id, ["smp_name", "smp_code"], Token);
        Assert.Equal(("Coast", "2"), (row!.Get<string>("smp_name"), row.Get<string>("smp_code")));
        Assert.Null(await dataverse.ReadAsync("smp_region", Guid.NewGuid(), ["smp_name"], Token));
        Assert.Equal("North", (await dataverse.ReadAsync<CaseWithAccount>("smp_case", _case, Token))!.AccountName);

        // It never creates a row by updating.
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => dataverse.UpdateAsync("smp_region", Guid.NewGuid(), new { smp_code = "3" }, Token))).Code);
        Assert.Single(Dataverse.Rows("smp_region"));

        var tag = await dataverse.CreateAsync("smp_tag", new { smp_name = "x" }, Token);
        await dataverse.LinkAsync(new("smp_tag", tag), "smp_case_tag", new("smp_case", _case), Token);
        await dataverse.UnlinkAsync(new("smp_case", _case), "smp_case_tag", new("smp_tag", tag), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.LinkAsync(new("smp_case", _case), "smp_case_tag", new("account", _account), Token));

        await dataverse.DeleteAsync("smp_region", id, Token);
        await dataverse.DeleteAsync("smp_region", id, Token);
        Assert.Empty(Dataverse.Rows("smp_region"));

        var all = new List<Guid>();
        for (var i = 0; i < 1100; i++) Dataverse.Add("smp_region", new { smp_code = "many" });
        await foreach (var region in dataverse.QueryAllAsync<Row>(FetchQuery.From("smp_region").Where("smp_code", Comparison.Equal, "many"), Token)) all.Add(region.Id);
        Assert.Equal(1100, all.Distinct().Count());
        var page = await dataverse.QueryAsync<Row>(FetchQuery.From("smp_region"), new PageRequest(Size: 500), Token);
        Assert.Equal(500, (await dataverse.QueryAsync<Row>(FetchQuery.From("smp_region"), new PageRequest(page.NextToken, 500), Token)).Items.Count);
    }

    [Theory]
    [InlineData("adx_identity_passwordhash")]
    [InlineData("adx_identity_securitystamp")]
    public async Task A_registration_with_a_column_for_signing_in_stops_the_start(string column)
    {
        // A handler filters and sorts only by columns that its registration reads, so these are all the ways in.
        foreach (var register in (Action<PortaqorBuilder>[])
        [
            p => Contact(p).Reads(column).Handle((_, _, _) => throw new NotSupportedException()),
            p => Contact(p).Reads("lastname").Writes(column).Handle((_, _, _) => throw new NotSupportedException()),
            p => p.Operation<None, None>("bad").OnRecord("smp_case", _ => Guid.Empty, Privilege.Read).ReadsFrom("contact", column).Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()),
            p => p.Operation<None, None>("bad").OnList("contact").Reads("lastname", column).Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()),
            p => p.Operation<None, None>("bad").OnCreate("contact").Writes(column).Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()),
        ])
        {
            var stopped = await Assert.ThrowsAnyAsync<Exception>(async () => await (await TetherWorld.StartAsync(register, Dataverse)).DisposeAsync());
            Assert.Contains($"'{column}'", stopped.Message, StringComparison.Ordinal);
        }

        static OperationBuilder<RecordContext, None, None> Contact(PortaqorBuilder p) => p.Operation<None, None>("bad").OnRecord("contact", _ => Guid.Empty, Privilege.Write).Allow(Rule.SignedIn());
    }

    [Fact]
    public async Task Columns_for_signing_in_stay_closed_for_the_application_too()
    {
        var dataverse = _world.Call().AsApplication("test");
        var contact = Dataverse.Add("contact", new { lastname = "Example" });

        foreach (var column in new[] { "adx_identity_passwordhash", "adx_identity_securitystamp" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.ReadAsync("contact", contact, [column], Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.UpdateAsync("contact", contact, new Dictionary<string, object?> { [column] = "x" }, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.CreateAsync("contact", new Dictionary<string, object?> { [column] = "x" }, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.QueryAsync<Row>(FetchQuery.From("contact").Where(column, Comparison.IsNotEmpty), new PageRequest(), Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.QueryAsync<Row>(FetchQuery.From("contact").OrderBy(column), new PageRequest(), Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.QueryAsync<Row>(
                TetherWorld.Parse($"<fetch><entity name='account'><link-entity name='contact' from='parentcustomerid' to='accountid' alias='c'><attribute name='{column}'/></link-entity></entity></fetch>"), new PageRequest(), Token));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.ReadAsync<ContactWithHash>("contact", contact, Token));
        Assert.DoesNotContain(Dataverse.Requests.Operations, request => request.DecodedAddress.Contains("adx_identity", StringComparison.Ordinal) || request.Body.Contains("adx_identity", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_or_update_by_key_has_one_effect()
    {
        var dataverse = _world.Call().AsApplication("test");
        string[] key = ["smp_number"];

        var first = await dataverse.UpsertAsync("smp_case", key, new { smp_number = "K-1", smp_title = "One" }, Token);
        Assert.Equal(first, await dataverse.UpsertAsync("smp_case", key, new { smp_number = "K-1", smp_title = "Two" }, Token));
        Assert.Equal("Two", Dataverse.Find("smp_case", first)!["smp_title"]);

        // Two at the same moment: both find nothing, and the second create is refused by the key.
        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => dataverse.UpsertAsync("smp_case", key, new { smp_number = "K-2", smp_title = $"{i}" }, Token)));
        Assert.Single(ids.Distinct());

        // The answer is lost and the caller asks again.
        Dataverse.Faults.Add(Fault.DropAfterwards(), request => request.Method == "PATCH", 1);
        await Assert.ThrowsAsync<PortaqorException>(() => dataverse.UpsertAsync("smp_case", key, new { smp_number = "K-1", smp_title = "Three" }, Token));
        Assert.Equal(first, await dataverse.UpsertAsync("smp_case", key, new { smp_number = "K-1", smp_title = "Three" }, Token));

        await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.UpsertAsync("smp_case", ["smp_title"], new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dataverse.UpsertAsync("smp_case", key, new { smp_title = "x" }, Token));

        // Many: old ones, new ones, and one key twice, of which the last wins.
        var result = await dataverse.UpsertManyAsync("smp_case", key,
            [.. Enumerable.Range(0, 150).Select(i => (object)new { smp_number = $"K-{i}", smp_title = $"Row {i}" }), new { smp_number = "k-3", smp_title = "Last" }], Token);
        Assert.Empty(result.Failures);
        Assert.Equal((first, result.Ids[3]), (result.Ids[1], result.Ids[150]));
        Assert.Equal(150, Dataverse.Rows("smp_case").Count(row => ((string?)row["smp_number"])?.StartsWith("K-", StringComparison.OrdinalIgnoreCase) == true));
        Assert.Equal(("Last", "Row 149"), (Dataverse.Find("smp_case", result.Ids[3]!.Value)!["smp_title"], Dataverse.Find("smp_case", result.Ids[149]!.Value)!["smp_title"]));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(100, 1)]
    [InlineData(101, 2)]
    [InlineData(201, 3)]
    public async Task Distinct_updates_send_one_message_per_hundred_and_never_batch_a_single_row(int count, int requests)
    {
        var dataverse = _world.Call().AsApplication("test");
        var rows = Enumerable.Range(0, count).Select(i =>
            new RowUpdate(Dataverse.Add("smp_case", new { smp_number = $"U-{i}" }), new { smp_title = $"New {i}" })).ToArray();

        var result = await dataverse.UpdateManyAsync("smp_case", rows, Token);

        Assert.Empty(result.Failures);
        Assert.Equal(requests, Dataverse.Requests.All.Count);
        Assert.DoesNotContain(Dataverse.Requests.All, request => request.Table == "$batch");
        for (var i = 0; i < count; i++) Assert.Equal($"New {i}", Dataverse.Find("smp_case", rows[i].Id)!["smp_title"]);
    }

    [Fact]
    public async Task Repeated_updates_keep_the_order_of_each_row_even_when_new_rows_follow_repetitions()
    {
        var dataverse = _world.Call().AsApplication("test");
        var ids = Enumerable.Range(0, 3).Select(i => Dataverse.Add("smp_case", new { smp_number = $"U-{i}" })).ToArray();
        int[] order = [0, 0, 1, 2, 1, 0, 1];
        var rows = order.Select((index, i) => new RowUpdate(ids[index], new { smp_title = $"New {i}" })).ToArray();

        Assert.Empty((await dataverse.UpdateManyAsync("smp_case", rows, Token)).Failures);
        Assert.Equal(3, Dataverse.Requests.All.Count);
        for (var i = 0; i < ids.Length; i++) Assert.Equal($"New {Array.LastIndexOf(order, i)}", Dataverse.Find("smp_case", ids[i])!["smp_title"]);
    }

    [Fact]
    public async Task Many_updates_name_each_failed_row_and_keep_their_order()
    {
        var dataverse = _world.Call().AsApplication("test");
        var ids = Enumerable.Range(0, 120).Select(i => Dataverse.Add("smp_case", new { smp_number = $"U-{i}" })).ToList();
        var missing = Guid.NewGuid();
        List<RowUpdate> updates = [.. ids.Select(id => new RowUpdate(id, new { smp_title = "first" })), new(ids[5], new { smp_title = "second" }), new(missing, new { smp_title = "x" })];

        var result = await dataverse.UpdateManyAsync("smp_case", updates, Token);

        Assert.Equal([new(121, "denied")], result.Failures);
        Assert.Equal("second", Dataverse.Find("smp_case", ids[5])!["smp_title"]);
        Assert.Equal("first", Dataverse.Find("smp_case", ids[119])!["smp_title"]);
        Assert.Null(Dataverse.Find("smp_case", missing));
        Assert.Equal(("smp_case", null, "smp_title"), _world.Access.Changes[^1]);
    }

    [Fact]
    public async Task A_custom_message_is_called_once()
    {
        Dataverse.Action("smp_DoIt", parameters => new System.Text.Json.Nodes.JsonObject { ["Sum"] = (int)parameters["First"]! + 1 });
        var call = _world.Call();
        var dataverse = call.AsApplication("test");

        Assert.Equal(6, (await dataverse.ExecuteAsync<Answer>("smp_DoIt", new { First = 5 }, Token)).Sum);
        Assert.Equal(None.Value, await dataverse.ExecuteAsync<None>("smp_DoIt", new Dictionary<string, object> { ["First"] = 1 }, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => dataverse.ExecuteAsync<None>("accounts(1)/x", null, Token));

        Dataverse.Requests.Clear();
        Dataverse.Faults.Next(Fault.DropAfterwards());
        await Assert.ThrowsAsync<PortaqorException>(() => dataverse.ExecuteAsync<None>("smp_DoIt", new { First = 5 }, Token));
        Assert.Equal(1, Dataverse.Requests.Count);
        Assert.True(call.Effects.Possible);
    }

    // Long lists -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_closed_gate_stops_reads_and_writes()
    {
        var call = await RecordCallAsync();
        call.Gate.Close(new PortaqorException(ErrorCode.Denied, "Access ended."));

        await Assert.ThrowsAsync<PortaqorException>(() => call.Record.ReadAsync<CaseRow>(Token));
        await Assert.ThrowsAsync<PortaqorException>(() => call.Record.UpdateAsync(new { smp_title = "x" }, Token));
        await Assert.ThrowsAsync<PortaqorException>(() => call.AsApplication("test").ReadAsync("account", _account, ["name"], Token));
        await Assert.ThrowsAsync<PortaqorException>(() => call.AsApplication("test").GetTokenAsync(Token));
        Assert.Equal(0, Dataverse.Requests.Count);
        Assert.False(call.Effects.Possible && Dataverse.Requests.Writes.Count > 0);
    }

    public enum Kind
    {
        Repair = 1,
        Return = 2,
    }

    internal sealed record CaseRow(string? Smp_Title, string? Smp_Number, [property: JsonPropertyName("smp_kind@label")] string? KindLabel, Guid? Smp_AccountId);

    internal sealed record Heading([property: JsonPropertyName("smp_caseid")] Guid Id, string? Smp_Title, [property: JsonPropertyName("@version")] string Version);

    internal sealed record CaseWithAccount([property: JsonPropertyName("smp_accountid@label")] string? AccountName);

    internal sealed record ContactWithHash(string? LastName, [property: JsonPropertyName("adx_identity_passwordhash")] string? Hash);

    internal sealed record Answer(int Sum);
}
