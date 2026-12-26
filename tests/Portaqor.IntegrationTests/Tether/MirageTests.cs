using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Hosting;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>
/// The main paths on the simulated Dataverse, which is not our own code. The tests share its rows, so each of them looks only for its own ones.
/// </summary>
[Collection("Mirage")]
public sealed class MirageTests(MirageFixture mirage, MirageTests.Restoration restoration) : IClassFixture<MirageTests.Restoration>
{
    private static readonly RowAccess Everything = new RowAccess.Application(RowPredicate.Everything);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Guid Case(int number) => new($"ca5e0000-0000-4000-8000-{number:x12}");

    private static Guid Account(int number) => new($"0a000000-0000-4000-8000-{number:x12}");

    private static async Task<TetherWorld> StartAsync(MirageEnvironment environment, Action<PortaqorBuilder>? register = null, string pages = "pages", string jobs = "jobs", string name = "Production")
    {
        var resource = environment.Main.Dataverse.GetLeftPart(UriPartial.Authority);
        return await TetherWorld.StartAsync(
            register,
            settings: new() { ["Portaqor:Environments:main:Url"] = resource },
            token: async (request, token) =>
            {
                Assert.Equal(resource, request.Url.GetLeftPart(UriPartial.Authority));
                var identity = request.Purpose is DataversePurpose.Pages ? pages : jobs;
                return new DataverseToken(await environment.ApplicationTokenAsync(identity, cancellationToken: token), DateTimeOffset.UtcNow.AddMinutes(50));
            },
            environmentName: name);
    }

    private async Task RunAsync(Func<MirageEnvironment, TetherWorld, Task> test, Action<PortaqorBuilder>? register = null)
    {
        var environment = await mirage.EnvironmentAsync();
        restoration.IsNeeded = true;
        await using var world = await StartAsync(environment, register);
        await test(environment, world);
    }

    private static async Task<JsonElement> StoredAsync(MirageEnvironment environment, string address)
    {
        using var client = environment.Client();
        return await client.GetFromJsonAsync<JsonElement>(address, Token);
    }

    [Fact]
    public async Task Rows_are_created_read_changed_linked_and_deleted() => await RunAsync(async (environment, world) =>
    {
        var dataverse = world.Call().AsApplication("test");
        var due = new DateTimeOffset(2026, 7, 1, 10, 11, 12, TimeSpan.Zero);
        var ada = environment.Main.Contacts["ada"];
        var id = await dataverse.CreateAsync("smp_case", new { smp_title = "Pump <\"&'> 雪", smp_number = "TETHER-1", smp_priority = 192350002, smp_accountid = Account(2), smp_contactid = ada }, Token);
        var order = await dataverse.CreateAsync("smp_workorder", new { smp_name = "Order", smp_scheduledon = due, smp_caseid = id }, Token);

        var call = world.Call();
        var row = (await world.Connection.FindAsync(call, new RowAccess.Application(RowPredicate.Equal("smp_accountid", Account(2))), "smp_case", id, ["smp_title", "smp_priority", "smp_accountid", "smp_description"], Token))!;
        Assert.Equal(("Pump <\"&'> 雪", 192350002, Account(2), null), (row.Values.Get<string>("smp_title"), row.Values.Get<int>("smp_priority"), row.Values.Get<Guid>("smp_accountid"), row.Values.Get<string>("smp_description")));
        Assert.Null(await world.Connection.FindAsync(call, new RowAccess.Application(RowPredicate.Equal("smp_accountid", Account(4))), "smp_case", id, ["smp_title"], Token));
        Assert.Equal(due, (await dataverse.ReadAsync("smp_workorder", order, ["smp_scheduledon"], Token))!.Get<DateTimeOffset>("smp_scheduledon"));

        // The checked version, and then an old one.
        var changed = (await world.Connection.UpdateAsync(call, new CheckedUpdate(row, new Dictionary<string, object?> { ["smp_title"] = "Changed", ["smp_accountid"] = null }), Token))!;
        Assert.NotEqual(row.ETag, changed.ETag);
        Assert.Equal(("Changed", null), (changed.Values.Get<string>("smp_title"), changed.Values.Get<Guid?>("smp_accountid")));
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => world.Connection.UpdateAsync(call, new CheckedUpdate(row, new Dictionary<string, object?> { ["smp_title"] = "Late" }), Token))).Code);
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => world.Connection.DeleteAsync(call, row, Token))).Code);
        Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(() => dataverse.CreateAsync("smp_case", new { smp_number = "TETHER-1" }, Token))).Code);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => dataverse.UpdateAsync("smp_case", Guid.NewGuid(), new { smp_title = "Ghost" }, Token))).Code);

        var tag = await dataverse.CreateAsync("smp_tag", new { smp_name = "Urgent" }, Token);
        var isLinked = new (string, RowPredicate)[]
        {
            ("smp_case", RowPredicate.AllOf(RowPredicate.Equal("smp_caseid", id), RowPredicate.Related("smp_tag", "smp_tagid", "smp_caseid", RowPredicate.Equal("smp_name", "Urgent"), new Intersect("smp_case_smp_tag", "smp_caseid", "smp_tagid")))),
            ("smp_case", RowPredicate.Equal("smp_caseid", id)),
            ("smp_case", RowPredicate.Equal("smp_caseid", Guid.NewGuid())),
        };
        Assert.Equal([false, true, false], await world.Connection.ExistAsync(call, isLinked, Token));
        await dataverse.LinkAsync(new("smp_case", id), "smp_case_smp_tag", new("smp_tag", tag), Token);
        Assert.Equal([true, true, false], await world.Connection.ExistAsync(call, isLinked, Token));
        await dataverse.UnlinkAsync(new("smp_tag", tag), "smp_case_smp_tag", new("smp_case", id), Token);
        Assert.Equal([false, true, false], await world.Connection.ExistAsync(call, isLinked, Token));

        await world.Connection.DeleteAsync(call, changed, Token);
        Assert.Null(await dataverse.ReadAsync("smp_case", id, ["smp_title"], Token));
        // Its work order went with it.
        Assert.Null(await dataverse.ReadAsync("smp_workorder", order, ["smp_name"], Token));
    });

    [Fact]
    public async Task Six_thousand_rows_with_equal_sort_values_come_once_each() => await RunAsync(
        async (environment, world) =>
        {
            // More than the 5,000 rows of the largest page. They go straight into the simulator, which takes seconds instead of minutes, in an order that is
            // not that of their IDs. Only a restart removes them quickly.
            await using var fresh = new Afterwards(environment.RestartAsync);
            var rows = Enumerable.Range(0, 6000).Select(_ => Guid.NewGuid()).ToList();
            await environment.CommandAsync("rows", "smp_tag", new JsonArray([.. rows.Select(id => new JsonObject { ["smp_tagid"] = id, ["smp_name"] = "Equal" })]));
            var expected = rows.Order().ToList();

            var call = world.Call("tag.list");
            call.Allow(Decision.Allowed(new AuthorizationInfo("test", []), new RowAccess.Application(RowPredicate.Equal("smp_name", "Equal"))));
            var seen = new List<Guid>();
            await foreach (var row in call.List.QueryAllAsync<Row>(FetchQuery.From("smp_tag").Select("smp_name").OrderBy("smp_name"), Token)) seen.Add(row.Id);
            Assert.Equal(expected, seen.Order());

            // The same for Portaqor's own questions, whose pages are larger.
            var ids = await world.Application.FindIdsAsync(world.Environment, "smp_tag", RowPredicate.Equal("smp_name", "Equal"), 10_000, DataversePurpose.Jobs, Token);
            Assert.Equal(expected, ids!.Order());
            Assert.Null(await world.Application.FindIdsAsync(world.Environment, "smp_tag", RowPredicate.Equal("smp_name", "Equal"), 900, DataversePurpose.Jobs, Token));
        },
        p => p.Operation<None, None>("tag.list").OnList("smp_tag").Reads("smp_name").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()));

    [Theory]
    [InlineData("<filter type='or'><condition attribute='smp_title' operator='not-null'/><condition attribute='smp_title' operator='null'/></filter>")]
    [InlineData("<filter type='or'><filter><condition attribute='smp_title' operator='not-null'/></filter><filter type='or'><condition attribute='smp_caseid' operator='not-null'/></filter></filter>")]
    [InlineData("<link-entity name='account' from='accountid' to='smp_accountid' link-type='outer' alias='a'><attribute name='name'/></link-entity>")]
    [InlineData("<filter><link-entity name='account' from='accountid' to='smp_accountid' link-type='not any'><filter><condition attribute='name' operator='eq' value='nobody'/></filter></link-entity></filter>")]
    [InlineData("<filter type='or'><condition attribute='smp_caseid' operator='not-null'/><link-entity name='account' from='accountid' to='smp_accountid' link-type='any'><filter><condition attribute='accountid' operator='not-null'/></filter></link-entity></filter>")]
    public async Task A_filter_of_the_handler_never_widens_the_list(string filter)
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = await StartAsync(environment, p => p.Operation<None, None>("case.list").OnList("smp_case").Reads("smp_title", "smp_accountid").ReadsFrom("account", "accountid", "name").Allow(Rule.SignedIn())
            .Handle((_, _, _) => throw new NotSupportedException()));
        var call = world.Call("case.list");
        var allowed = RowPredicate.AnyOf(RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Equal("name", "Fernhollow North")), RowPredicate.Equal("smp_contactid", environment.Main.Contacts["cleo"]));

        var page = await world.Connection.QueryAsync(
            call, new RowAccess.Application(allowed), call.Definition!.Data, TetherWorld.Parse($"<fetch><entity name='smp_case'><attribute name='smp_title'/>{filter}</entity></fetch>"), new PageRequest(Size: 500), Token);

        Assert.Equal([Case(1), Case(2), Case(4), Case(7), Case(8)], page.Items.Select(row => row.Id).Order());
    }

    [Fact]
    public async Task Names_long_queries_and_hierarchies_work() => await RunAsync(async (environment, world) =>
    {
        var row = Assert.Single(await world.Application.QueryAsync(
            world.Environment, TetherWorld.Parse(
                $"<fetch><entity name='smp_case'><attribute name='smp_title'/><attribute name='smp_priority'/><attribute name='smp_accountid'/><filter><condition attribute='smp_caseid' operator='eq' value='{Case(1)}'/></filter>"
                + "<link-entity name='account' from='accountid' to='smp_accountid' alias='a'><attribute name='name'/></link-entity></entity></fetch>"), DataversePurpose.Pages, Token));
        Assert.Equal(("High", "Fernhollow North"), (row.Values["smp_priority@label"], row.Get<string>("a.name")));

        // Everything below the group, and not the other company.
        Assert.Equal(((int[])[1, 2, 3, 4, 6, 7]).Select(Account), (await world.Application.FindWithDescendantsAsync(world.Environment, "account", [Account(1)], 900, DataversePurpose.Pages, Token))!.Order());

        // 900 IDs do not fit into an address, so this is a batch.
        var ids = Enumerable.Range(0, 899).Select(_ => (object)Guid.NewGuid()).Append(Case(3)).ToList();
        Assert.Equal([Case(3)], await world.Application.FindIdsAsync(world.Environment, "smp_case", RowPredicate.In("smp_caseid", ids), 900, DataversePurpose.Pages, Token));

        var staff = await world.Application.FindRootRolesAsync(world.Environment, environment.Main.Staff["teamadmin"], Token);
        Assert.NotEmpty(staff);
        Assert.Empty(await world.Application.FindRootRolesAsync(world.Environment, Guid.NewGuid(), Token));
        var identity = await world.Application.WhoAmIAsync(world.Environment, Token);
        Assert.Equal(environment.Main.OrganizationId, identity.OrganizationId);
        Assert.NotEqual(identity.PagesUserId, identity.JobsUserId);
    });

    [Fact]
    public async Task Many_changes_name_the_failed_rows() => await RunAsync(async (_, world) =>
    {
        var call = world.Call(kind: CallKind.Job);
        var dataverse = call.AsApplication("test");
        var orders = await dataverse.CreateManyAsync("smp_order", [.. Enumerable.Range(0, 20).Select(i => new { smp_number = $"M-{i}" })], Token);
        Assert.Empty(orders.Failures);

        // Few rows, because each part of a batch takes the simulator a moment.
        var updates = orders.Ids.Select((id, i) => new RowUpdate(id!.Value, new { smp_total = i })).ToList();
        updates.Insert(12, new RowUpdate(Guid.NewGuid(), new { smp_total = 1 }));
        var result = await dataverse.UpdateManyAsync("smp_order", updates, Token);

        Assert.Equal([new(12, "denied")], result.Failures);
        Assert.Equal(19m, (await dataverse.ReadAsync("smp_order", orders.Ids[19]!.Value, ["smp_total"], Token))!.Get<decimal>("smp_total"));
    });

    [Fact]
    public async Task Create_or_update_by_key_has_one_effect() => await RunAsync(async (environment, world) =>
    {
        var dataverse = world.Call(kind: CallKind.Job).AsApplication("test");
        string[] key = ["smp_externalid"];

        var first = await dataverse.UpsertAsync("smp_import", key, new { smp_externalid = "X/1 <&'?+", smp_quantity = 1 }, Token);
        // The caller did not hear the answer and repeats it.
        Assert.Equal(first, await dataverse.UpsertAsync("smp_import", key, new { smp_externalid = "X/1 <&'?+", smp_quantity = 2 }, Token));
        Assert.Equal(2, (await dataverse.ReadAsync("smp_import", first, ["smp_quantity"], Token))!.Get<int>("smp_quantity"));

        var ids = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => dataverse.UpsertAsync("smp_import", key, new { smp_externalid = "X-2", smp_quantity = i }, Token)));
        Assert.Single(ids.Distinct());

        List<object> rows = [.. Enumerable.Range(0, 12).Select(i => new { smp_externalid = $"X-{i}", smp_quantity = i })];
        var many = await dataverse.UpsertManyAsync("smp_import", key, rows, Token);
        Assert.Empty(many.Failures);
        Assert.Equal(ids[0], many.Ids[2]);
        Assert.Equal(many.Ids, (await dataverse.UpsertManyAsync("smp_import", key, rows, Token)).Ids);
        var stored = await StoredAsync(environment, "smp_imports?$select=smp_externalid&$filter=startswith(smp_externalid,'X')");
        Assert.Equal(13, stored.GetProperty("value").GetArrayLength());
    });

    [Fact]
    public async Task A_missing_right_is_named() => await RunAsync(async (_, world) =>
    {
        // The pages may not create accounts.
        var refused = await Assert.ThrowsAsync<PortaqorException>(() => world.Call().AsApplication("test").CreateAsync("account", new { name = "x" }, Token));

        Assert.Equal(ErrorCode.Denied, refused.Code);
        Assert.Contains("prvCreateAccount", refused.Message, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public async Task A_plug_in_reads_the_reference_of_single_and_batched_writes() => await RunAsync(async (environment, world) =>
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await environment.AddWebhookAsync(new Uri(receiver.Url, "hook"));
        // Only this removes the step, which would slow down the other tests.
        await using var restored = new Afterwards(environment.ResetAsync);
        var call = world.Call(site: "partners");
        var dataverse = call.AsApplication("test");

        // Create, update and delete.
        var id = await dataverse.CreateAsync("smp_case", new { smp_title = "Tag" }, Token);
        await dataverse.UpdateAsync("smp_case", id, new { smp_title = "Tag 2" }, Token);
        // The simulator does not deliver the news of a row that is gone.
        await receiver.WaitForAsync(2, TimeSpan.FromSeconds(30));
        await dataverse.DeleteAsync("smp_case", id, Token);
        // One bad row in a bulk message, so the rows are sent as parts of a batch.
        await dataverse.CreateAsync("smp_case", new { smp_number = "TAKEN" }, Token);
        var batch = await dataverse.CreateManyAsync("smp_case", [new { smp_number = "B-1" }, new { smp_number = "TAKEN" }, new { smp_number = "B-2" }], Token);
        Assert.Equal([new(1, "conflict")], batch.Failures);

        var bodies = (await receiver.WaitForAsync(6, TimeSpan.FromSeconds(30))).Select(request => JsonElement.Parse(request.Text)).ToList();
        Assert.Equal(6, bodies.Count);
        Assert.All(bodies, body => Assert.Equal("TEST-REFERENCE", body.GetProperty("SharedVariables").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "tag").GetProperty("value").GetString()));
    });

    // Files, changes, limits -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_file_goes_up_and_comes_back() => await RunAsync(async (_, world) =>
    {
        var content = new byte[(2 * 1024 * 1024) + 12_345];
        new Random(1).NextBytes(content);
        var id = Guid.CreateVersion7();
        var note = new CheckedCreate("annotation", id, new Dictionary<string, object?>
        {
            ["subject"] = "Report", ["filename"] = "report.pdf", ["mimetype"] = "application/pdf", ["isdocument"] = true, ["objectid"] = new RowReference("smp_case", Case(1)),
        }, Everything);
        await world.Connection.CreateNoteFileAsync(world.Call(), note, new MemoryStream(content), _ => Task.CompletedTask, Token);

        var row = (await world.Connection.FindAsync(world.Call(), new RowAccess.Application(RowPredicate.Equal("objectid", Case(1))), "annotation", id, ["filename", "filesize", "mimetype"], Token))!;
        Assert.Equal(("report.pdf", content.Length, "application/pdf"), (row.Values.Get<string>("filename"), row.Values.Get<int>("filesize"), row.Values.Get<string>("mimetype")));
        Assert.Equal(content, await ReadAsync(row));

        await world.Connection.ReplaceNoteFileAsync(
            world.Call(), new CheckedUpdate(row, new Dictionary<string, object?> { ["filename"] = "new.txt", ["mimetype"] = "text/plain" }), new MemoryStream([1, 2, 3]), _ => Task.CompletedTask, Token);
        row = (await world.Connection.FindAsync(world.Call(), Everything, "annotation", id, ["filename", "subject"], Token))!;
        Assert.Equal(("new.txt", "Report"), (row.Values.Get<string>("filename"), row.Values.Get<string>("subject")));
        Assert.Equal([1, 2, 3], await ReadAsync(row));

        async Task<byte[]> ReadAsync(CheckedRow of)
        {
            await using var stream = await world.Connection.OpenNoteFileAsync(world.Call(), of, Token);
            using var all = new MemoryStream();
            await stream.CopyToAsync(all, Token);
            return all.ToArray();
        }
    });

    [Fact]
    public async Task Changes_are_followed_and_an_expired_marker_is_noticed() => await RunAsync(async (environment, world) =>
    {
        var dataverse = world.Call(kind: CallKind.Job).AsApplication("test");
        var order = await dataverse.CreateAsync("smp_order", new { smp_number = "CT-1" }, Token);
        var gone = await dataverse.CreateAsync("smp_order", new { smp_number = "CT-2" }, Token);
        var (first, marker) = await ReadAllAsync(world, null);
        Assert.Contains(order, first.Select(row => row.Id));

        await dataverse.UpdateAsync("smp_order", order, new { smp_total = 5m }, Token);
        await dataverse.DeleteAsync("smp_order", gone, Token);
        var next = await ReadAsync(world, marker);
        Assert.Equal([order], next.Changed.Select(row => row.Id));
        Assert.Equal(5m, next.Changed[0].Get<decimal>("smp_total"));
        Assert.Equal([gone], next.Deleted);

        // The marker has the time of its first reading. Dataverse keeps changes for some days only.
        var year = $"%2f{DateTime.UtcNow.Year}%20";
        Assert.Contains(year, marker, StringComparison.OrdinalIgnoreCase);
        Assert.True((await ReadAsync(world, marker.Replace(year, "%2f2020%20", StringComparison.OrdinalIgnoreCase))).MustReadAgain);
        Assert.False((await ReadAsync(world, next.Marker)).MustReadAgain);

        static Task<ChangePage> ReadAsync(TetherWorld world, string? marker) => world.Application.ReadChangesAsync(world.Environment, "smp_order", ["smp_number", "smp_total"], marker, Token);

        static async Task<(List<Row> Rows, string Marker)> ReadAllAsync(TetherWorld world, string? marker)
        {
            var rows = new List<Row>();
            while (true)
            {
                var page = await ReadAsync(world, marker);
                rows.AddRange(page.Changed);
                marker = page.Marker!;
                if (!page.HasMore) return (rows, marker);
            }
        }
    });

    [Fact]
    public async Task A_throttled_page_hears_when_to_come_back() => await RunAsync(async (environment, world) =>
    {
        var dataverse = world.Call().AsApplication("test");
        await dataverse.ReadAsync("smp_case", Case(1), ["smp_title"], Token);
        await environment.ThrottleAsync(1);

        PortaqorException? refused = null;
        for (var i = 0; i < 5 && refused is null; i++) refused = await Record.ExceptionAsync(() => dataverse.ReadAsync("smp_case", Case(1), ["smp_title"], Token)) as PortaqorException;

        Assert.Equal(ErrorCode.Unavailable, refused!.Code);
        Assert.InRange(refused.RetryAfter!.Value, TimeSpan.FromSeconds(6), TimeSpan.FromMinutes(5));
        await environment.ThrottleAsync(null);
    });

    [Fact]
    public async Task A_throttled_job_leaves_the_pages_alone()
    {
        var environment = await mirage.EnvironmentAsync();
        restoration.IsNeeded = true;
        // The limit counts the last five minutes, so the pages use somebody who has sent nothing yet.
        await using var world = await StartAsync(environment, pages: "noimpersonation");
        var page = world.Call().AsApplication("test");
        var job = world.Call(kind: CallKind.Job).AsApplication("test");
        var users = new List<Guid>();
        foreach (var dataverse in new[] { page, job })
        {
            var id = await dataverse.CreateAsync("smp_order", new { smp_number = $"BY-{users.Count}" }, Token);
            users.Add((await StoredAsync(environment, $"smp_orders({id})?$select=_createdby_value")).GetProperty("_createdby_value").GetGuid());
        }

        Assert.Equal(2, users.Distinct().Count());
        await using var restored = new Afterwards(() => environment.ThrottleAsync(null));
        await environment.ThrottleAsync(20);
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = Task.Run(async () =>
        {
            while (true) await job.ReadAsync("smp_case", Case(1), ["smp_title"], enough.Token);
        }, Token);
        var client = world.Get<DataverseClient>();
        await Eventually.TrueAsync(() => client.Budget(world.Environment, DataversePurpose.Jobs).State.Pause > TimeSpan.Zero);

        Assert.NotNull(await page.ReadAsync("smp_case", Case(1), ["smp_title"], Token));
        Assert.Equal(TimeSpan.Zero, client.Budget(world.Environment, DataversePurpose.Pages).State.Pause);
        // The job waits as long as Dataverse asks.
        Assert.False(waiting.IsCompleted);
        await enough.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    // Checks -----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Development")]
    public async Task A_system_administrator_is_refused_except_in_development(string name)
    {
        var environment = await mirage.EnvironmentAsync();
        await using (var world = await StartAsync(environment, name: name)) Assert.Empty((await CheckAsync<SignInCheck>(world)).Errors);

        await using (var world = await StartAsync(environment, jobs: "setup", name: name)) Judge(await CheckAsync<SignInCheck>(world), "jobs");

        // The pages get the role through a team.
        restoration.IsNeeded = true;
        using var client = environment.Client();
        var team = Guid.CreateVersion7();
        try
        {
            await using var world = await StartAsync(environment, name: name);
            var pages = (await world.Application.WhoAmIAsync(world.Environment, Token)).PagesUserId;
            var role = (await client.GetFromJsonAsync<JsonElement>("roles?$select=roleid&$filter=name eq 'System Administrator'", Token)).GetProperty("value")[0].GetProperty("roleid").GetGuid();
            await PostAsync("teams", new { teamid = team, name = "Administrators", teamtype = 0 });
            await PostAsync($"teams({team})/teamroles_association/$ref", new Dictionary<string, string> { ["@odata.id"] = $"{client.BaseAddress}roles({role})" });
            await PostAsync($"teams({team})/teammembership_association/$ref", new Dictionary<string, string> { ["@odata.id"] = $"{client.BaseAddress}systemusers({pages})" });
            Judge(await CheckAsync<SignInCheck>(world), "pages");

            async Task PostAsync(string address, object body)
            {
                using var answer = await client.PostAsJsonAsync(address, body, Token);
                Assert.True(answer.IsSuccessStatusCode, $"{address}: {await answer.Content.ReadAsStringAsync(Token)}");
            }
        }
        finally
        {
            (await client.DeleteAsync($"teams({team})", Token)).EnsureSuccessStatusCode();
        }

        void Judge(StartupReport report, string purpose)
        {
            Assert.Contains($"for {purpose} is a System Administrator", Assert.Single(name == "Development" ? report.Warnings : report.Errors), StringComparison.Ordinal);
            Assert.Empty(name == "Development" ? report.Errors : report.Warnings);
        }
    }

    [Fact]
    public async Task Tables_and_columns_are_compared_with_the_metadata()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var world = await StartAsync(environment, p =>
        {
            p.Operation<None, None>("right").OnRecord("smp_case", _ => Guid.Empty, Privilege.Write | Privilege.Delete).Reads("smp_title", "smp_priority", "createdon").ReadsFrom("account", "name").Writes("smp_title")
                .Lookup("smp_accountid", "account", rule: Rule.SignedIn()).Links("smp_case_smp_tag", "smp_tag", rule: Rule.SignedIn()).Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Files("right.files", "smp_case").Allow(Rule.SignedIn()).Notes(Rule.SignedIn()).Can(FileActions.List);
            p.CatchUp("right.sync", "smp_order").Reads("smp_number").Every("0 3 * * *").Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong").OnRecord("smp_case", _ => Guid.Empty, Privilege.Write).Reads("smp_titel").Writes("createdon").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("missing").OnList("smp_nothing").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Files("wrong.files", "smp_order").Allow(Rule.SignedIn()).Notes(Rule.SignedIn()).Can(FileActions.List);
            p.CatchUp("wrong.sync", "smp_case").Reads("smp_title").Every("0 3 * * *").Handle((_, _, _) => throw new NotSupportedException());
        });

        Assert.Equal(
            [
                "catch-up wrong.sync: change tracking is off for 'smp_case'. Switch it on in Dataverse.",
                "files wrong.files: 'smp_order' has no notes. Enable attachments for this table.",
                "operation missing: the table 'smp_nothing' does not exist, or the application user may not read its definition.",
                "operation wrong: 'smp_case' has no column 'smp_titel'.",
                "operation wrong: the column 'createdon' of 'smp_case' cannot be written.",
            ],
            (await CheckAsync<NamesCheck>(world)).Errors.Order(StringComparer.Ordinal));
    }

    private sealed class Afterwards(Func<Task> action) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await action();
    }

    private static async Task<StartupReport> CheckAsync<TCheck>(TetherWorld world)
        where TCheck : IEnvironmentCheck
    {
        var report = new StartupReport();
        await world.Services.GetServices<IEnvironmentCheck>().OfType<TCheck>().Single().CheckAsync(report, world.Environment, Token);
        return report;
    }

    /// <summary>Restores the environment for the next class. For every single test it would take too long.</summary>
    public sealed class Restoration(MirageFixture mirage) : IAsyncLifetime
    {
        public bool IsNeeded { get; set; }

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (IsNeeded) await (await mirage.EnvironmentAsync()).ResetAsync();
        }
    }
}
