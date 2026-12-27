using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Separate database pools race for the same durable deliveries.</summary>
public sealed class NotificationStoreTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Claim_looks_up_the_requested_scope_key_without_filtering_the_other_keys_of_the_same_type()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.notification (id, environment, site, originator_kind, originator_name, message_type, scope, scope_key, payload)
            SELECT gen_random_uuid(), 'main', 'customers', 'system', 'erp', 'review', 'case', i::text, '{}'
              FROM generate_series(1, 10000) i;
            ANALYZE portaqor.notification
            """);
        var plan = (string)(await test.ScalarAsync("EXPLAIN (FORMAT JSON) " + NotificationStore.Claim,
            Parameters.Text("main"), Parameters.Text("customers"), Parameters.Id(Guid.NewGuid()), Parameters.Texts([]),
            Parameters.Texts(["review"]), Parameters.Texts(["case"]), Parameters.Texts(["9999"]), Parameters.Time(TimeSpan.FromDays(1))))!;

        using var document = JsonDocument.Parse(plan);
        Assert.True(Nodes(document.RootElement[0].GetProperty("Plan")).Any(node =>
            node.TryGetProperty("Index Name", out var index) && index.GetString() == "notification_lookup"
            && node.TryGetProperty("Index Cond", out var condition) && condition.GetString()!.Contains("scope_key", StringComparison.Ordinal)), plan);

        static IEnumerable<JsonElement> Nodes(JsonElement node) =>
            node.TryGetProperty("Plans", out var plans) ? plans.EnumerateArray().SelectMany(Nodes).Prepend(node) : [node];
    }

    [Fact]
    public async Task Across_hosts_only_one_tab_claims_each_delivery_for_each_contact()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var here = world.First.Services.GetRequiredService<NotificationStore>();
        var there = (await world.AddInstanceAsync()).Services.GetRequiredService<NotificationStore>();
        var call = world.System();
        var contact = Guid.NewGuid();
        var work = world.First.Services.GetRequiredService<WorkUnits>().Begin();
        NotificationStore.Add(work, call.Site, call.Originator, new Notification("greeting", "{}"u8.ToArray(), Roles: ["Team"], Contacts: [contact]));
        await work.CommitAsync(Token);

        var first = await RaceAsync();
        var other = Assert.Single(await there.ClaimAsync(call.Site, Guid.NewGuid(), ["Team"], [new("greeting")], Token));
        Assert.Equal(first.DeliveryId, other.DeliveryId);
        Assert.NotEqual(first.Lease, other.Lease);
        await here.SettleAsync(call.Site, Guid.NewGuid(), [first.Lease], [], [], Token);
        await there.SettleAsync(world.System("partners").Site, contact, [], [first.Lease], [], Token);
        Assert.Empty(await ClaimAsync(here));

        await here.SettleAsync(call.Site, contact, [], [first.Lease], [], Token);
        var second = await RaceAsync();
        Assert.Equal(first.DeliveryId, second.DeliveryId);
        Assert.NotEqual(first.Lease, second.Lease);
        await here.SettleAsync(call.Site, contact, [first.Lease], [], [], Token);
        await there.SettleAsync(call.Site, contact, [], [first.Lease], [], Token);
        Assert.Empty(await ClaimAsync(there));

        await world.ExecuteAsync("UPDATE portaqor.notification_receipt SET lease_until = now() + interval '10 seconds'");
        await here.SettleAsync(call.Site, contact, [], [], [second.Lease], Token);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt WHERE lease_until > now() + interval '20 seconds'"));
        await world.ExecuteAsync("UPDATE portaqor.notification_receipt SET lease_until = now() - interval '1 second'");
        await there.SettleAsync(call.Site, contact, [], [], [second.Lease], Token);
        await here.SettleAsync(call.Site, contact, [second.Lease], [], [], Token);
        var third = await RaceAsync();
        Assert.Equal(first.DeliveryId, third.DeliveryId);
        Assert.NotEqual(second.Lease, third.Lease);
        await there.SettleAsync(call.Site, contact, [third.Lease], [], [], Token);
        await here.SettleAsync(call.Site, contact, [third.Lease], [], [], Token);
        Assert.Empty(await ClaimAsync(here));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt WHERE acknowledged_at IS NOT NULL AND lease IS NULL"));

        async Task<ClaimedNotice> RaceAsync()
        {
            var batches = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => ClaimAsync(i % 2 == 0 ? here : there)));
            return Assert.Single(batches.SelectMany(batch => batch));
        }

        Task<IReadOnlyList<ClaimedNotice>> ClaimAsync(NotificationStore store) =>
            store.ClaimAsync(call.Site, contact, ["Team"], [new("greeting"), new("greeting")], Token);
    }

    [Fact]
    public async Task Scope_site_audience_and_sender_exclusion_are_checked_before_leasing()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var store = world.First.Services.GetRequiredService<NotificationStore>();
        var sender = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var site = world.System().Site;
        var work = world.First.Services.GetRequiredService<WorkUnits>().Begin();
        var originator = new Originator(OriginatorKind.Contact, sender, "ignored");
        var message = new Notification("review", "123"u8.ToArray(), "topic", "One", ["Team"], [contact], sender);
        NotificationStore.Add(work, site, originator, message);
        await work.CommitAsync(Token);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification WHERE originator_name IS NULL AND contact_id IS NOT NULL"));

        NoticeFilter[] filters = [new("review", "topic", "One")];
        Assert.Empty(await store.ClaimAsync(world.System("partners").Site, contact, ["Team"], filters, Token));
        Assert.Empty(await store.ClaimAsync(site, sender, ["Team"], filters, Token));
        Assert.Empty(await store.ClaimAsync(site, Guid.NewGuid(), ["team"], filters, Token));
        Assert.Empty(await store.ClaimAsync(site, contact, [], [new("review"), new("review", "topic", "one"), new("review", "form", "One")], Token));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt"));
        var result = Assert.Single(await store.ClaimAsync(site, contact, [], filters, Token));
        Assert.Equal((message.Type, message.Scope, message.Key), (result.Type, result.Scope, result.Key));
        Assert.Equal(message.Payload, result.Payload);
    }

    [Fact]
    public async Task A_failed_commit_is_invisible_and_expiry_precedes_the_sweep_that_cascades_to_receipts()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Retention:Notifications"] = "01:00:00" });
        var store = world.First.Services.GetRequiredService<NotificationStore>();
        var units = world.First.Services.GetRequiredService<WorkUnits>();
        var call = world.System();
        var failed = units.Begin();
        var message = new Notification("greeting", "{}"u8.ToArray());
        NotificationStore.Add(failed, call.Site, call.Originator, message);
        failed.Add(WorkPhase.Write, "SELECT portaqor.require(false, 'PQ004')", []);
        await Assert.ThrowsAsync<PortaqorException>(() => failed.CommitAsync(Token));
        Assert.Empty(await ClaimAsync(Guid.NewGuid()));

        var work = units.Begin();
        for (var index = 0; index < 12; index++) NotificationStore.Add(work, call.Site, call.Originator, message);
        await work.CommitAsync(Token);
        var contact = Guid.NewGuid();
        Assert.Equal(8, (await ClaimAsync(contact)).Count);
        Assert.Equal(4, (await ClaimAsync(contact)).Count);
        Assert.Empty(await ClaimAsync(contact));
        await world.ExecuteAsync("UPDATE portaqor.notification SET created_at = now() - interval '2 hours'");
        Assert.Empty(await ClaimAsync(Guid.NewGuid()));

        var fresh = units.Begin();
        NotificationStore.Add(fresh, call.Site, call.Originator, message);
        await fresh.CommitAsync(Token);
        Assert.Single(await ClaimAsync(contact));
        Assert.False(await store.RunBatchAsync(Token));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification"));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt"));

        Task<IReadOnlyList<ClaimedNotice>> ClaimAsync(Guid id) => store.ClaimAsync(call.Site, id, [], [new("greeting")], Token);
    }
}
