using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Rift;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Events of a webhook that is registered in Dataverse, with recorded bodies.</summary>
public sealed class DataverseHookTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Key = "dataverse-key-0123456789-0123456789-0123";

    private readonly ConcurrentQueue<(DataverseChange Change, string EventId, Originator Originator)> _handled = new();
    private readonly FakePortal _portal = new();
    private FakeDataverse _dataverse = null!;
    private Func<EventContext, DataverseChange, CancellationToken, Task> _handler = (_, _, _) => Task.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        await _portal.StartAsync();
        _dataverse = await new FakeDataverse("main").StartAsync();
        _dataverse.Table("smp_Case", table => table.Text("smp_Note", 500_000).Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Title");
        _dataverse.ManyToMany("smp_case_contact", "smp_case", "contact");
    }

    public async ValueTask DisposeAsync()
    {
        await _dataverse.DisposeAsync();
        await _portal.DisposeAsync();
    }

    public sealed record CaseKey(Guid Id);

    [Theory]
    [InlineData("event")]
    [InlineData("write")]
    [InlineData("contact")]
    [InlineData("site")]
    public async Task An_event_write_or_explicit_clear_revokes_access_on_another_instance(string change)
    {
        await using var world = await StartAsync(withCases: true);
        var second = await world.AddInstanceAsync();
        await Product.WaitForChangeListenerAsync(world.Product, second);
        var contact = _dataverse.Add("contact", new { lastname = "Agent" });
        var row = _dataverse.Add("smp_case", new { smp_title = "open" });
        using var remote = second.Client(contact);
        using var local = world.Product.Client(contact);
        async Task<HttpStatusCode> ReadAsync(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/v1/customers/operations/case.read", new CaseKey(row), RiftWorld.Token);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await ReadAsync(local));
        Assert.Equal(HttpStatusCode.OK, await ReadAsync(remote));
        var before = _dataverse.Requests.For("smp_case").Count;
        Assert.Equal(HttpStatusCode.OK, await ReadAsync(remote));
        Assert.Equal(before, _dataverse.Requests.For("smp_case").Count);
        if (change is "contact" or "site")
        {
            _dataverse.Update("smp_case", row, new { smp_title = "closed" });
            var access = Echo.EchoWorld.Call(world.Product, new Originator(OriginatorKind.Contact, contact), "customers").Access;
            if (change == "contact") await access.ClearContactAsync(contact, RiftWorld.Token);
            else await access.ClearSiteAsync("customers", RiftWorld.Token);
        }
        else if (change == "event")
        {
            _dataverse.AddWebhook("smp_case", "Update", new Uri(world.Product.Url, "/v1/hooks/dataverse/cases"), "X-Key", Key);
            _dataverse.Update("smp_case", row, new { smp_title = "closed" });
            await _dataverse.WebhooksSentAsync();
            Assert.Equal(202, Assert.Single(_dataverse.WebhookDeliveries).Status);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/operations/case.close") { Content = JsonContent.Create(new CaseKey(row)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var response = await local.SendAsync(request, RiftWorld.Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(RiftWorld.Token));
        }

        Assert.Equal(HttpStatusCode.Forbidden, await ReadAsync(local));
        await Eventually.PassesAsync(async () => Assert.Equal(HttpStatusCode.Forbidden, await ReadAsync(remote)), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_change_arrives_with_row_and_columns_and_without_values()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Create", "Update", "Delete");
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var row = _dataverse.Add("smp_case", new { smp_title = "MARKED-VALUE" });
        _dataverse.Update("smp_case", row, new { smp_note = "MARKED-VALUE" });
        _dataverse.Delete("smp_case", row);

        await world.WaitForJobsAsync("succeeded", 3);
        Assert.Equal(["Create", "Delete", "Update"], _handled.Select(entry => entry.Change.Message).Order());
        Assert.All(_handled, entry => Assert.Equal(new RowReference("smp_case", row), entry.Change.Row));
        Assert.All(_handled, entry => Assert.InRange(entry.Change.OccurredAt, before, DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.All(_handled, entry => Assert.Equal(new Originator(OriginatorKind.System, Name: "dataverse"), entry.Originator));
        Assert.Contains("smp_note", _handled.Single(entry => entry.Change.Message == "Update").Change.Columns);
        Assert.Contains("smp_title", _handled.Single(entry => entry.Change.Message == "Create").Change.Columns);
        Assert.Empty(_handled.Single(entry => entry.Change.Message == "Delete").Change.Columns);
        Assert.Equal(3, _handled.Select(entry => entry.EventId).Distinct().Count());
        Assert.DoesNotContain("MARKED-VALUE", await world.DumpAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handler_that_changes_the_row_does_not_start_itself()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Update");
        _handler = async (_, change, token) => await UpdateAsync("jobs", change.Row.Id, "from the handler", null, token);
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });

        _dataverse.Update("smp_case", row, new { smp_title = "two" });

        await world.WaitForJobsAsync("succeeded", 1);
        await Eventually.TrueAsync(() => _dataverse.WebhookDeliveries.Count == 2);
        Assert.All(_dataverse.WebhookDeliveries, delivery => Assert.Equal(202, delivery.Status));
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Single(_handled);
        // It is asked for by the registration: another event of the same caller gets own changes too.
        var body = _dataverse.WebhookDeliveries.Single(delivery => delivery.Body.Contains("from the handler", StringComparison.Ordinal)).Body;
        await world.SendAsync("dataverse", "everything", body, ("X-Key", Key));
        Assert.Equal((2, 2), await world.CountAsync());
    }

    [Fact]
    public async Task Changes_of_others_arrive_whoever_they_act_for()
    {
        var admin = _dataverse.Application("other", _dataverse.Administrator);
        var person = _dataverse.User("Ada Example", Guid.NewGuid(), _dataverse.Administrator);
        await using var world = await StartAsync();
        Register(world, "smp_case", "Update");
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });

        await UpdateAsync("other", row, "by another application", null, RiftWorld.Token);
        await UpdateAsync("other", row, "by the portal for a person", person, RiftWorld.Token);
        await UpdateAsync("pages", row, "by Portaqor", null, RiftWorld.Token);

        await world.WaitForJobsAsync("succeeded", 2);
        await _dataverse.WebhooksSentAsync();
        Assert.Equal(3, _dataverse.WebhookDeliveries.Count);
        Assert.Equal((2, 2), await world.CountAsync());
        Assert.NotEqual(admin.UserId, person);
    }

    [Fact]
    public async Task A_change_that_a_plugin_made_because_of_an_own_one_arrives()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Update");
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });
        await UpdateAsync("jobs", row, "two", null, RiftWorld.Token);
        await _dataverse.WebhooksSentAsync();
        Assert.Equal((0, 0), await world.CountAsync());

        var body = JsonNode.Parse(_dataverse.WebhookDeliveries.Single().Body)!;
        body["Depth"] = 2;
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("dataverse", "changed", body.ToJsonString(), ("X-Key", Key))).Status);

        Assert.Equal((1, 1), await world.CountAsync());
    }

    [Fact]
    public async Task A_link_names_the_row_that_it_starts_from()
    {
        await using var world = await StartAsync();
        Register(world, null, "Associate", "Disassociate");
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });
        var contact = _dataverse.Add("contact", new { lastname = "Example" });

        _dataverse.Link("smp_case_contact", row, contact);
        _dataverse.Unlink("smp_case_contact", row, contact);

        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal(["Associate", "Disassociate"], _handled.Select(entry => entry.Change.Message).Order());
        Assert.All(_handled, entry => Assert.Equal(new RowReference("smp_case", row), entry.Change.Row));
    }

    [Fact]
    public async Task A_change_that_was_too_large_arrives_without_columns()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Update");
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });

        _dataverse.Update("smp_case", row, new { smp_note = new string('x', 300_000) });

        await world.WaitForJobsAsync("succeeded", 1);
        var change = Assert.Single(_handled).Change;
        Assert.Equal(new RowReference("smp_case", row), change.Row);
        Assert.Empty(change.Columns);
    }

    [Fact]
    public async Task The_second_attempt_of_Dataverse_is_the_same_event()
    {
        await using var world = await StartAsync(services => services.AddSingleton<IJobStarter>(provider => new FailsOnce(provider.GetRequiredService<JobStarter>())));
        Register(world, "smp_case", "Create");

        _dataverse.Add("smp_case", new { smp_title = "one" });

        await world.WaitForJobsAsync("succeeded", 1);
        await _dataverse.WebhooksSentAsync();
        Assert.Equal([503, 202], _dataverse.WebhookDeliveries.Select(delivery => delivery.Status));
        // Also when the first answer got lost after the event was stored
        await world.SendAsync("dataverse", "changed", _dataverse.WebhookDeliveries[0].Body, ("X-Key", Key));
        Assert.Equal((1, 1), await world.CountAsync());
    }

    [Fact]
    public async Task A_webhook_for_one_table_refuses_other_tables_before_queuing_work()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Create");
        _dataverse.Add("smp_case", new { smp_title = "one" });
        await _dataverse.WebhooksSentAsync();
        var body = JsonNode.Parse(Assert.Single(_dataverse.WebhookDeliveries).Body)!;
        var valid = body.ToJsonString();
        body["PrimaryEntityName"] = "smp_order";

        Assert.Equal(HttpStatusCode.BadRequest, (await world.SendAsync("dataverse", "cases", body.ToJsonString(), ("X-Key", Key))).Status);
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("dataverse", "cases", valid, ("X-Key", Key))).Status);
        await world.WaitForJobsAsync("succeeded", 2);
    }

    [Fact]
    public async Task A_table_webhook_rejects_conflicting_rows_and_missing_step_identity_before_storage()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Create");
        _dataverse.Add("smp_case", new { smp_title = "one" });
        await _dataverse.WebhooksSentAsync();
        var valid = JsonNode.Parse(Assert.Single(_dataverse.WebhookDeliveries).Body)!;
        Task<Answer> SendAsync(JsonNode body) => world.SendAsync("dataverse", "cases", body.ToJsonString(), ("X-Key", Key));

        foreach (var change in new Action<JsonNode>[]
        {
            body => (body["PrimaryEntityName"], body["PrimaryEntityId"]) = ("smp_order", Guid.Empty),
            body => body["InputParameters"]![0]!["value"]!["LogicalName"] = "smp_order",
            body => body["InputParameters"]![0]!["value"]!["Id"] = Guid.NewGuid(),
            body =>
            {
                var second = body["InputParameters"]![0]!.DeepClone();
                second["value"]!["Id"] = Guid.NewGuid();
                body["InputParameters"]!.AsArray().Add(second);
            },
            body => body["OwningExtension"]!["Id"] = Guid.Empty,
            body => body["InitiatingUserId"] = Guid.Empty,
            body => body["Depth"] = 0,
        })
        {
            var body = valid.DeepClone();
            change(body);
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(body)).Status);
        }

        Assert.Equal((1, 1), await world.CountAsync());
        // Associate has no primary row, only the target from which the link starts.
        valid["MessageName"] = "Associate";
        valid["PrimaryEntityName"] = "none";
        valid["PrimaryEntityId"] = Guid.Empty;
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(valid)).Status);
        await world.WaitForJobsAsync("succeeded", 2);
    }

    [Fact]
    public async Task A_record_bound_custom_api_can_notify_about_its_row_without_exposing_its_inputs()
    {
        var notified = new ConcurrentQueue<RowReference>();
        _handler = (_, change, _) =>
        {
            if (change.Message == "smp_ReviewCase") notified.Enqueue(change.Row);
            return Task.CompletedTask;
        };
        await using var world = await StartAsync();
        Register(world, "smp_case", "Create");
        var row = _dataverse.Add("smp_case", new { smp_title = "one" });
        await _dataverse.WebhooksSentAsync();
        var body = JsonNode.Parse(Assert.Single(_dataverse.WebhookDeliveries).Body)!;
        body["MessageName"] = "smp_ReviewCase";
        body["OperationId"] = Guid.NewGuid();
        body["InputParameters"] = new JsonArray(
            new JsonObject { ["key"] = "Target", ["value"] = new JsonObject { ["Id"] = row, ["LogicalName"] = "smp_case" } },
            new JsonObject { ["key"] = "Reason", ["value"] = "private-bound-input" });

        Task<Answer> SendAsync() => world.SendAsync("dataverse", "cases", body.ToJsonString(), ("X-Key", Key));
        var response = await SendAsync();
        Assert.Equal(HttpStatusCode.Accepted, response.Status);
        Assert.Equal(response.Reference, (await SendAsync()).Reference);
        body["MessageName"] = "smp_AnotherAction";
        body["OperationId"] = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync()).Status);
        await world.WaitForJobsAsync("succeeded", 3);
        Assert.Equal(new RowReference("smp_case", row), Assert.Single(notified));
        Assert.DoesNotContain("private-bound-input", await world.DumpAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_of_another_organization_is_refused()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Create");
        _dataverse.Add("smp_case", new { smp_title = "one" });
        await _dataverse.WebhooksSentAsync();
        var before = await world.CountAsync();
        var body = JsonNode.Parse(_dataverse.WebhookDeliveries.Single().Body)!;
        body["OrganizationId"] = Guid.NewGuid();
        body["OperationId"] = Guid.NewGuid();

        var answer = await world.SendAsync("dataverse", "changed", body.ToJsonString(), ("X-Key", Key));

        Assert.Equal((HttpStatusCode.Forbidden, "denied"), (answer.Status, answer.Code));
        Assert.Equal(before, await world.CountAsync());

        // The right organization is known by now, so an outage neither lets a stranger in nor loses an event.
        _dataverse.Available = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await world.SendAsync("dataverse", "changed", body.ToJsonString(), ("X-Key", Key))).Status);
        var right = JsonNode.Parse(_dataverse.WebhookDeliveries.Single().Body)!;
        right["OperationId"] = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("dataverse", "changed", right.ToJsonString(), ("X-Key", Key))).Status);
        Assert.Equal((before.Events + 1, before.Jobs + 1), await world.CountAsync());
    }

    [Fact]
    public async Task An_event_waits_while_the_right_organization_is_not_known()
    {
        var isAway = false;
        await using var world = await StartAsync(services => RiftWorld.Connect(services, real => new ScriptedConnection(real) { HasNoIdentity = () => isAway }));
        isAway = true;
        Register(world, "smp_case", "Create");

        _dataverse.Add("smp_case", new { smp_title = "one" });

        // Dataverse has tried twice by itself.
        await _dataverse.WebhooksSentAsync();
        Assert.Equal([503, 503], _dataverse.WebhookDeliveries.Select(delivery => delivery.Status));
        Assert.Equal((0, 0), await world.CountAsync());
        isAway = false;
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("dataverse", "changed", _dataverse.WebhookDeliveries[0].Body, ("X-Key", Key))).Status);
    }

    [Fact]
    public async Task A_body_that_names_no_row_or_no_operation_is_refused()
    {
        await using var world = await StartAsync();
        Register(world, "smp_case", "Update");
        _dataverse.Update("smp_case", _dataverse.Add("smp_case", new { smp_title = "one" }), new { smp_title = "two" });
        await _dataverse.WebhooksSentAsync();
        var right = _dataverse.WebhookDeliveries.Single().Body;
        await world.WaitForJobsAsync("succeeded", 1);

        foreach (var (name, change) in new Dictionary<string, Action<JsonNode>>
        {
            // As a step on UpdateMultiple sends it
            ["bulk"] = body => (body["PrimaryEntityId"], body["InputParameters"]) = (Guid.Empty, new JsonArray()),
            ["no operation"] = body => (body["OperationId"], body["RequestId"]) = (Guid.Empty, null),
            ["no step"] = body => body.AsObject().Remove("OwningExtension"),
            ["no depth"] = body => body["Depth"] = "one",
            ["wrong date"] = body => body["OperationCreatedOn"] = "2026-12-22",
            ["no organization"] = body => body["OrganizationId"] = null,
        })
        {
            var body = JsonNode.Parse(right)!;
            body["OperationId"] = Guid.NewGuid();
            change(body);
            Assert.True((await world.SendAsync("dataverse", "changed", body.ToJsonString(), ("X-Key", Key))).Status == HttpStatusCode.BadRequest, name);
        }

        foreach (var text in (string[])["{}", "[]", "5", "no json", right.Replace("\"Depth\"", "\"Depth\":1,\"Depth\"", StringComparison.Ordinal)])
            Assert.Equal(HttpStatusCode.BadRequest, (await world.SendAsync("dataverse", "changed", text, ("X-Key", Key))).Status);
        Assert.Equal((1, 1), await world.CountAsync());

        // A synchronous step has no system job, and its request tells the event.
        var synchronous = JsonNode.Parse(right)!;
        synchronous["OperationId"] = Guid.Empty;
        for (var count = 0; count < 2; count++) Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("dataverse", "changed", synchronous.ToJsonString(), ("X-Key", Key))).Status);
        Assert.Equal((2, 2), await world.CountAsync());
    }

    [Fact]
    public async Task A_contact_in_an_event_is_remembered_for_erasure_and_is_nobody_who_asks()
    {
        await using var world = await StartAsync();
        Register(world, "contact", "Create");

        var contact = _dataverse.Add("contact", new { lastname = "Example" });

        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal(contact, await world.ScalarAsync<Guid>("SELECT contact_id FROM portaqor.incoming_event"));
        Assert.Null(Assert.Single(_handled).Originator.ContactId);
        Assert.True(await world.ScalarAsync<bool>("SELECT contact_id IS NULL FROM portaqor.job"));
        await _dataverse.WebhooksSentAsync();
        var body = Assert.Single(_dataverse.WebhookDeliveries).Body;
        var reference = await world.ScalarAsync<string>("SELECT reference FROM portaqor.incoming_event");

        var data = world.Product.Services.GetRequiredService<ContactData>();
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), contact, _ => { }, RiftWorld.Token);

        // Keep enough to recognize a retry, even after deleting the job and the contact ID in the event.
        Assert.Equal((1, 0), await world.CountAsync());
        Assert.DoesNotContain(contact.ToString("D"), await world.DumpAsync(), StringComparison.OrdinalIgnoreCase);
        var repeated = await world.SendAsync("dataverse", "changed", body, ("X-Key", Key));
        Assert.Equal((HttpStatusCode.Accepted, reference), (repeated.Status, repeated.Reference));
        Assert.Equal((1, 0), await world.CountAsync());
        Assert.DoesNotContain(contact.ToString("D"), await world.DumpAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_queued_webhook_cannot_be_reinterpreted_as_another_table_or_action()
    {
        var site = new ProductSite("customers", _dataverse, _dataverse.Site("customers", DataModel.Standard), _portal);
        var handled = new ConcurrentQueue<string>();
        Task<RiftWorld> StartHostAsync(string? database) => RiftWorld.StartAsync(postgres, p =>
        {
            var caller = p.Caller("dataverse", CallerSignIn.ApiKey("X-Key"));
            caller.DataverseTableEvent("changed", database is null ? "smp_case" : "contact").Handle((_, change, _) =>
            {
                handled.Enqueue(change.Row.Table);
                return Task.CompletedTask;
            });
            caller.DataverseAction<OrderChanged>("review", database is null ? "smp_ReviewCase" : "smp_ReviewOrder").Handle((_, order, _) =>
            {
                handled.Enqueue(order.Number);
                return Task.CompletedTask;
            });
        }, new() { ["Portaqor:Callers:dataverse:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}" },
            sites: [site], database: database, runsJobs: database is not null);

        string database;
        JsonNode action;
        await using (var receiver = await StartHostAsync(null))
        {
            database = receiver.Product.Database;
            Register(receiver, "smp_case", "Create");
            _dataverse.Add("smp_case", new { smp_title = "one" });
            await _dataverse.WebhooksSentAsync();
            action = JsonNode.Parse(Assert.Single(_dataverse.WebhookDeliveries).Body)!;
            action["MessageName"] = "smp_ReviewCase";
            action["PrimaryEntityName"] = "none";
            action["PrimaryEntityId"] = Guid.Empty;
            action["InputParameters"] = new JsonArray(new JsonObject { ["key"] = "number", ["value"] = "old" });
            Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "review", action.ToJsonString(), ("X-Key", Key))).Status);
            Assert.Equal((2, 2), await receiver.CountAsync());
        }

        await using var worker = await StartHostAsync(database);
        action["MessageName"] = "smp_ReviewOrder";
        action["OperationId"] = Guid.NewGuid();
        action["InputParameters"]![0]!["value"] = "new";
        Assert.Equal(HttpStatusCode.Accepted, (await worker.SendAsync("dataverse", "review", action.ToJsonString(), ("X-Key", Key))).Status);
        await Eventually.PassesAsync(async () =>
            Assert.Equal(3L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NOT NULL")));
        Assert.Equal(["new"], handled);
        Assert.Equal(2L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'denied'"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Queued_events_cannot_change_kind_even_with_the_same_input_and_event_id(bool legacy, bool paused)
    {
        var site = new ProductSite("customers", _dataverse, _dataverse.Site("customers", DataModel.Standard), _portal);
        var handled = new ConcurrentQueue<string>();
        Task HandleAsync(EventContext _, OrderChanged order, CancellationToken token)
        {
            handled.Enqueue(order.Number);
            return Task.CompletedTask;
        }

        Task HandleChangeAsync(EventContext _, DataverseChange change, CancellationToken token)
        {
            handled.Enqueue(change.Message);
            return Task.CompletedTask;
        }

        Task<RiftWorld> StartHostAsync(string? database, bool oldWorker = false) => RiftWorld.StartAsync(postgres, p =>
        {
            var caller = p.Caller("dataverse", CallerSignIn.ApiKey("X-Key"));
            var original = database is null || oldWorker;
            caller.DataverseEvent(original ? "changed" : "restricted").Handle(HandleChangeAsync);
            caller.DataverseTableEvent(original ? "restricted" : "changed", "smp_case").Handle(HandleChangeAsync);
            caller.DataverseAction<OrderChanged>(original ? "review" : "typed", "smp_ReviewCase").Handle(HandleAsync);
            caller.Event<OrderChanged>(original ? "typed" : "review").EventIdHeader("X-Id").Handle(HandleAsync);
            caller.Event<OrderChanged>("unchanged").EventIdHeader("X-Id").Handle(HandleAsync);
        }, new()
        {
            ["Portaqor:Callers:dataverse:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}",
            ["Portaqor:Paused"] = paused ? "true" : "false",
        }, sites: [site], database: database, runsJobs: database is not null, services: services =>
        {
            if (!oldWorker) return;
            services.Remove(services.Single(service => service.ImplementationType == typeof(HookWork)));
            services.AddSingleton<HookWork>();
            services.AddSingleton<IWorkSource, VersionOneHooks>();
        });

        string database;
        string id;
        await using (var receiver = await StartHostAsync(null))
        {
            database = receiver.Product.Database;
            Register(receiver, "smp_case", "Create");
            _dataverse.Add("smp_case", new { smp_title = "one" });
            await _dataverse.WebhooksSentAsync();
            var body = Assert.Single(_dataverse.WebhookDeliveries).Body;
            Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "restricted", body, ("X-Key", Key))).Status);
            var action = JsonNode.Parse(body)!;
            action["MessageName"] = "smp_ReviewCase";
            action["PrimaryEntityName"] = "none";
            action["PrimaryEntityId"] = Guid.Empty;
            action["InputParameters"] = new JsonArray(new JsonObject { ["key"] = "number", ["value"] = "old" });
            Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "review", action.ToJsonString(), ("X-Key", Key))).Status);
            id = await receiver.ScalarAsync<string>("SELECT event_id FROM portaqor.incoming_event WHERE event = 'review'");
            Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "typed", """{"number":"old"}""", ("X-Key", Key), ("X-Id", id))).Status);
            Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "unchanged", """{"number":"ok"}""", ("X-Key", Key), ("X-Id", "order-1"))).Status);
            if (legacy) await receiver.ExecuteAsync("UPDATE portaqor.job SET job_version = 1");
            else
            {
                Assert.Equal("changed:3,restricted:4,review:5,typed:2,unchanged:2", await receiver.ScalarAsync<string>("""
                    SELECT string_agg(i.event || ':' || j.job_version, ',' ORDER BY i.event)
                    FROM portaqor.incoming_event i JOIN portaqor.job j ON j.id = i.job_id
                    """));
                Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("dataverse", "unchanged", """{"number":"control"}""", ("X-Key", Key), ("X-Id", "order-2"))).Status);
                await receiver.ExecuteAsync("UPDATE portaqor.job SET job_version = 1 WHERE context ->> 'eventId' = 'order-2'");
            }

            if (paused) await receiver.ExecuteAsync("UPDATE portaqor.job SET released = true");
        }

        if (!legacy)
        {
            // An old instance gets the version 1 control but cannot take any version written by a new instance.
            await using var old = await StartHostAsync(database, oldWorker: true);
            await old.WaitForJobsAsync("succeeded", 1);
            Assert.True(handled.TryDequeue(out var control));
            Assert.Equal("control", control);
            Assert.Equal(5L, await old.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued' AND attempt = 0"));
        }

        await using var worker = await StartHostAsync(database);
        Assert.Equal(HttpStatusCode.Accepted, (await worker.SendAsync("dataverse", "unchanged", """{"number":"new"}""", ("X-Key", Key), ("X-Id", id))).Status);
        if (paused) await worker.ExecuteAsync("UPDATE portaqor.job SET released = true");
        await Eventually.PassesAsync(async () =>
            Assert.Equal(legacy ? 3L : 7L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NOT NULL")));
        Assert.Equal(["new", "ok"], handled.Order());
        if (legacy)
        {
            Assert.Equal("hook:dataverse:review", await worker.ScalarAsync<string>("SELECT job_type FROM portaqor.job WHERE state = 'failed'"));
            Assert.Equal(3L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued' AND attempt = 0"));
        }
        else Assert.Equal(4L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'denied'"));
    }

    // The same claim SQL as in 1.0, with the version range that its event workers advertised.
    private sealed class VersionOneHooks(HookWork hooks) : IWorkSource
    {
        public IReadOnlyList<WorkType> Types { get; } = [.. hooks.Types.Select(type => type with { OldestVersion = 1, Version = 1 })];
    }

    [Fact]
    public async Task A_contact_webhook_job_remains_exportable_and_erasable_after_the_event_key_expires()
    {
        await using var world = await StartAsync();
        Register(world, "contact", "Create");
        var contact = _dataverse.Add("contact", new { lastname = "Example" });
        await world.WaitForJobsAsync("succeeded", 1);
        var job = await world.ScalarAsync<Guid>("SELECT id FROM portaqor.job");
        await world.ExecuteAsync("UPDATE portaqor.incoming_event SET received_at = now() - interval '31 days'");
        var retention = world.Product.Services.GetServices<IRetentionTask>().OfType<TableRetention>().Single(task => task.Name == "incoming_event");
        await retention.RunBatchAsync(RiftWorld.Token);
        Assert.Equal((0, 1), await world.CountAsync());

        var data = world.Product.Services.GetRequiredService<ContactData>();
        await using var export = new StringWriter();
        await data.ExportAsync("main", contact, export, RiftWorld.Token);
        Assert.Equal(job, (Guid)JsonNode.Parse(export.ToString())!["jobs"]![0]!["id"]!);
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), contact, _ => { }, RiftWorld.Token);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.DoesNotContain(contact.ToString("D"), await world.DumpAsync(), StringComparison.OrdinalIgnoreCase);
    }

    private void Register(RiftWorld world, string? table, params string[] messages)
    {
        foreach (var message in messages) _dataverse.AddWebhook(table, message, new Uri(world.Product.Url, "/v1/hooks/dataverse/changed"), "X-Key", Key);
    }

    private async Task UpdateAsync(string application, Guid row, string title, Guid? forUser, CancellationToken cancellationToken)
    {
        using var client = _dataverse.Client(application);
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"smp_cases({row:D})") { Content = JsonContent.Create(new { smp_title = title }) };
        if (forUser is { } user) request.Headers.Add("MSCRMCallerID", user.ToString("D"));
        using var response = await client.SendAsync(request, cancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private Task<RiftWorld> StartAsync(Action<IServiceCollection>? services = null, bool withCases = false) => RiftWorld.StartAsync(postgres, p =>
    {
        if (withCases)
        {
            p.Operation<CaseKey, None>("case.read").OnRecord("smp_case", input => input.Id, Privilege.Read)
                .Allow(Rule.All(Rule.SignedIn(), Rule.Where("smp_title = 'open'"))).ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<CaseKey, None>("case.close").OnRecord("smp_case", input => input.Id, Privilege.Write).Writes("smp_title").Allow(Rule.SignedIn())
                .Handle(async (context, _, token) =>
                {
                    await context.Record.UpdateAsync(new { smp_title = "closed" }, token);
                    return None.Value;
                });
        }

        var caller = p.Caller("dataverse", CallerSignIn.ApiKey("X-Key"));
        caller.DataverseEvent("changed").Handle(async (context, change, token) =>
        {
            _handled.Enqueue((change, context.EventId, context.Originator));
            await _handler(context, change, token);
        });
        caller.DataverseTableEvent("cases", "smp_case").Handle((context, change, token) => _handler(context, change, token));
        caller.DataverseEvent("everything", ignoreOwnChanges: false).Handle((_, _, _) => Task.CompletedTask);
    }, new() { ["Portaqor:Callers:dataverse:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}" },
        services: services, sites: [new ProductSite("customers", _dataverse, _dataverse.Site("customers", DataModel.Standard), _portal)], runsJobs: true);

    /// <summary>The database is away for the first event.</summary>
    private sealed class FailsOnce(IJobStarter real) : IJobStarter
    {
        private int _count;

        public void Add(UnitOfWork work, JobStart start)
        {
            if (Interlocked.Increment(ref _count) == 1) throw new PortaqorException(ErrorCode.Unavailable, "No connection is free.");
            real.Add(work, start);
        }

        public Task CheckLimitAsync(CallState call, CancellationToken cancellationToken) => real.CheckLimitAsync(call, cancellationToken);
    }
}
