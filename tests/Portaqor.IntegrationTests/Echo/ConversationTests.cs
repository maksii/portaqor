using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationTests(PostgresFixture postgres)
{
    private static readonly object[] Order = [new { name = "order", key = "a" }];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<EchoWorld> StartAsync(Dictionary<string, string?>? settings = null) => EchoWorld.StartAsync(postgres, settings, register: p =>
    {
        p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
            .Conversations<Comment>(keep: 2, idle: TimeSpan.FromMinutes(1)).LeaveAfter(TimeSpan.FromSeconds(2));
    });

    [Fact]
    public async Task Private_conversations_have_no_public_hint_or_contact_id_and_marks_and_end_reach_the_other_instance()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order, on: second);
        await using var c = await world.OpenAsync(cam, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada, on: second);
        using var other = world.Client(ben);
        using var tab = world.Client(ben, on: second);
        using var third = world.Client(cam);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        Guid[] pair = [left, right];
        var before = (await RequestAsync(third)).GetRawText();
        var position = c.Position;
        var cursor = await world.ScalarAsync("SELECT count(*) FROM portaqor.event");
        var room = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        var request = Guid.NewGuid();
        await RequestAsync(first, "send", [right], room, request, new { text = "private" });
        var answer = await RequestAsync(other, viewers: [left]);
        foreach (var contact in new[] { ada, ben, cam }) Assert.DoesNotContain(contact.ToString(), answer.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("private", answer.GetProperty("entries")[0].GetProperty("data").GetProperty("text").GetString());
        Assert.Equal(1, answer.GetProperty("unread").GetInt32());
        Assert.Equal(1, (await RequestAsync(tab)).GetProperty("private").GetArrayLength());
        await RequestAsync(other, "mark", pair, room, through: 1);
        Assert.Equal(0, (await RequestAsync(tab, viewers: pair)).GetProperty("unread").GetInt32());
        Assert.Equal(before, (await RequestAsync(third)).GetRawText());
        Assert.Empty((await RequestAsync(third, viewers: pair)).GetProperty("entries").EnumerateArray());
        await RequestAsync(third, "send", pair, room, request, new { text = "extra" }, expected: 409);
        await RequestAsync(third, "mark", pair, room, through: 1, expected: 409);
        await RequestAsync(third, "end", pair, room, expected: 409);
        var replay = await world.AskAsync(cam, Order, after: position, on: second);
        Assert.Equal(200, replay.Status);
        Assert.Empty(replay.Body.GetProperty("events").EnumerateArray());
        Assert.Equal(cursor, await world.ScalarAsync("SELECT count(*) FROM portaqor.event"));
        Assert.DoesNotContain("private", c.Raw, StringComparison.Ordinal);
        await RequestAsync(other, "end", [left], room);
        Assert.Empty((await RequestAsync(first, viewers: pair)).GetProperty("entries").EnumerateArray());
        await RequestAsync(first, "send", pair, room, request, new { text = "private" }, expected: 409);
        Assert.Equal(0L, await CountAsync(world));
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM pg_class WHERE relnamespace = 'portaqor'::regnamespace AND relname IN ('conversation', 'conversation_send') AND relpersistence = 'u'"));
    }

    [Fact]
    public async Task Concurrent_sends_have_one_order_replays_survive_eviction_and_old_marks_and_ends_cannot_damage_newer_work()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var second = world.Client(ben, on: await world.AddInstanceAsync());
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var request = Guid.NewGuid();
        async Task SendAsync(HttpClient client, Guid key) => await RequestAsync(client, "send", id: room, request: key, data: new { text = "one" });
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendAsync(first, request)));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SendAsync(i % 2 == 0 ? first : second, Guid.NewGuid())));
        await SendAsync(first, request);
        var entries = (await RequestAsync(second)).GetProperty("entries");
        Assert.Equal([8, 9], entries.EnumerateArray().Select(e => e.GetProperty("sequence").GetInt32()));
        var expiry = await world.ScalarAsync("SELECT expires_at FROM portaqor.conversation");
        await RequestAsync(first, "mark", id: room, through: 9);
        await RequestAsync(first, "mark", id: room, through: 1);
        Assert.Equal(0, (await RequestAsync(first)).GetProperty("unread").GetInt32());
        Assert.Equal(expiry, await world.ScalarAsync("SELECT expires_at FROM portaqor.conversation"));
        await RequestAsync(first, "end", id: room);
        var next = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        Assert.NotEqual(room, next);
        await RequestAsync(first, "end", id: room, expected: 409);
        Assert.Equal(next, (await RequestAsync(second)).GetProperty("id").GetGuid());
        await world.ExecuteAsync("UPDATE portaqor.conversation SET expires_at = now()");
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(second)).GetProperty("id").ValueKind);
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
    }

    [Fact]
    public async Task Only_current_authorized_viewers_can_act_and_only_valid_values_in_the_right_scope()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        using var client = world.Client(ada);
        await RequestAsync(client, expected: 409);
        await using var stream = await world.OpenAsync(ada, [.. Order, new { name = "order", key = "b" }]);
        await stream.UntilAsync("ready");
        var foreign = (await RequestAsync(client, key: "b")).GetProperty("me").GetGuid();
        await RequestAsync(client, "open", [foreign], expected: 409);
        await RequestAsync(client, "open", [], expected: 400);
        await RequestAsync(client, "open", [Guid.NewGuid()], expected: 409);
        await RequestAsync(client, scope: "topic", expected: 403);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "a", extra = true }, expected: 400);
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = new string('a', 5000) }, expected: 400);
        await RequestAsync(client, "send", id: room, data: new { text = "a" }, expected: 400);
        world.Rules.Refuse(ada, "order/a");
        await RequestAsync(client, expected: 403);
        await RequestAsync(client, "open", expected: 403);
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "hidden" }, expected: 403);
        await RequestAsync(client, "mark", id: room, through: 0, expected: 403);
        await RequestAsync(client, "end", id: room, expected: 403);
        world.Rules.Allow(ada, "order/a");
        world.Rules.Unclear = "order/a";
        await RequestAsync(client, expected: 503);
        world.Rules.Unclear = null;
        Assert.Empty((await RequestAsync(client)).GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task A_reload_keeps_a_private_room_but_an_unrelated_viewer_cannot_keep_it_after_the_final_close()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        var second = await world.AddInstanceAsync();
        await using var c = await world.OpenAsync(Guid.NewGuid(), Order, on: second);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", [right], room, Guid.NewGuid(), new { text = "one" });
        await a.DisposeAsync();
        await b.DisposeAsync();
        var again = await world.OpenAsync(ada, Order, on: second);
        await again.UntilAsync("ready");
        await Task.Delay(TimeSpan.FromMilliseconds(2400), Token);
        Assert.Equal(room, (await RequestAsync(first, viewers: [right])).GetProperty("id").GetGuid());

        await again.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
    }

    [Fact]
    public async Task Conversation_actions_share_the_rate_limit_even_on_reads()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Limits:PerMinute"] = "2" });
        var ada = Guid.NewGuid();
        await using var stream = await world.OpenAsync(ada, Order);
        await stream.UntilAsync("ready");
        using var client = world.Client(ada);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "one" });
        var refusal = await RequestAsync(client, expected: 429);
        Assert.Equal("limited", refusal.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_remaining_instance_cleans_up_after_a_kill()
    {
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var first = await cluster.StartHostAsync();
        var second = await cluster.StartHostAsync();
        var ada = cluster.AddContact();
        using var display = cluster.Client(first.Url, ada);
        await using var stream = await PageStream.OpenAsync(display, "customers", new { scopes = Order, jobs = Array.Empty<Guid>() });
        await stream.UntilAsync("ready");
        using var client = cluster.Client(second.Url, ada);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { status = "busy" });
        const string Count = "SELECT (SELECT count(*) FROM portaqor.conversation) + (SELECT count(*) FROM portaqor.conversation_send)";
        Assert.Equal(2L, await cluster.ScalarAsync<long>(Count));
        await first.KillAsync();
        await Eventually.TrueAsync(async () => await cluster.ScalarAsync<long>(Count) == 0, TimeSpan.FromSeconds(55), "deleting an abandoned conversation");
    }

    [Fact]
    public async Task Erasing_a_recipient_ends_only_their_conversations_in_that_environment_and_exports_omit_private_notes()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await using var other = await world.OpenAsync(ben, Order, site: "shop");
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), other.UntilAsync("ready"));
        using var author = world.Client(ada);
        using var recipient = world.Client(ben);
        using var shop = world.Client(ben, site: "shop");
        var viewer = (await RequestAsync(recipient)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(author, "open", [viewer])).GetProperty("id").GetGuid();
        await RequestAsync(author, "send", [viewer], room, Guid.NewGuid(), new { text = "private-note" });
        await RequestAsync(shop, "open", site: "shop");
        var data = world.First.Services.GetRequiredService<ContactData>();
        using var export = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        await data.ExportAsync("main", ben, export, Token);
        Assert.DoesNotContain("private-note", export.ToString(), StringComparison.Ordinal);
        Assert.Equal(3L, await CountAsync(world));
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        Assert.Equal(1L, await CountAsync(world));
        Assert.Equal("other", await world.ScalarAsync("SELECT environment FROM portaqor.conversation"));
        Assert.Empty((await RequestAsync(author)).GetProperty("private").EnumerateArray());
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    public async Task Erasing_a_contact_also_ends_a_conversation_whose_key_names_them(string format)
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var key = $"order-{ben.ToString(format).ToUpperInvariant()}";
        await using var page = await world.OpenAsync(ada, [new { name = "order", key }]);
        await page.UntilAsync("ready");
        using var author = world.Client(ada);
        var room = (await RequestAsync(author, "open", key: key)).GetProperty("id").GetGuid();
        await RequestAsync(author, "send", id: room, request: Guid.NewGuid(), data: new { text = "temporary" }, key: key);
        Assert.Equal(2L, await CountAsync(world));
        await world.First.Services.GetRequiredService<ContactData>().EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        Assert.Equal(0L, await CountAsync(world));
    }

    private static Task<object?> CountAsync(EchoWorld world) =>
        world.ScalarAsync("SELECT (SELECT count(*) FROM portaqor.conversation) + (SELECT count(*) FROM portaqor.conversation_send)");

    private static async Task<JsonElement> RequestAsync(
        HttpClient client, string action = "read", Guid[]? viewers = null, Guid? id = null, Guid? request = null, object? data = null, long? through = null,
        string scope = "order", string key = "a", int expected = 200, string site = "customers")
    {
        using var response = await client.PostAsJsonAsync($"/v1/{site}/conversation", new { scope, key, action, viewers, id, request, data, through }, Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True((int)response.StatusCode == expected, $"{response.StatusCode} for {action}, wanted {expected}: {body}");
        return body;
    }
}
