using System.Net.Http.Json;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationUnreadTests(PostgresFixture postgres)
{
    private static readonly object[] Order = [new { name = "order", key = "a" }];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<EchoWorld> StartAsync(ConversationOptions? options = null, int limit = 60) =>
        EchoWorld.StartAsync(postgres, new() { ["Portaqor:Limits:PerMinute"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture) }, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(2, TimeSpan.FromMinutes(1), options ?? new ConversationOptions()));

    [Fact]
    public async Task One_summary_covers_the_room_and_four_private_chats_without_text_or_unrelated_groups()
    {
        await using var world = await StartAsync(new ConversationOptions { History = ConversationHistory.Retained });
        var second = await world.AddInstanceAsync();
        var (ada, ben, cam, dan) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order, on: second);
        await using var c = await world.OpenAsync(cam, Order);
        await using var d = await world.OpenAsync(dan, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"), d.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: second);
        using var third = world.Client(cam);
        using var fourth = world.Client(dan);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var one = (await RequestAsync(third)).GetProperty("me").GetGuid();
        var two = (await RequestAsync(fourth)).GetProperty("me").GetGuid();
        Guid[]?[] groups = [null, [right], [right, one], [right, two], [right, one, two], [one, two]];
        var rooms = new List<Guid>();
        foreach (var group in groups)
        {
            var id = (await RequestAsync(first, "open", group)).GetProperty("id").GetGuid();
            rooms.Add(id);
            await RequestAsync(first, "send", group, id);
        }

        var summaries = await ReadDuringExpiryAsync(world, first, other, rooms.Count);
        Assert.Equal(0, summaries[0].GetProperty("all").GetInt32());
        var summary = summaries[1];
        Assert.Equal(["all", "private"], summary.EnumerateObject().Select(field => field.Name));
        Assert.Equal(1, summary.GetProperty("all").GetInt32());
        var chats = summary.GetProperty("private").EnumerateArray().ToArray();
        Assert.Equal(4, chats.Length);
        Assert.All(chats, chat =>
        {
            Assert.Equal(["viewers", "unread"], chat.EnumerateObject().Select(field => field.Name));
            Assert.Contains(right, chat.GetProperty("viewers").EnumerateArray().Select(e => e.GetGuid()));
            Assert.Equal(1, chat.GetProperty("unread").GetInt32());
        });
        Assert.DoesNotContain("private-text", summary.GetRawText(), StringComparison.Ordinal);

        await RequestAsync(other, "mark", [left], rooms[1], through: 1);
        await RequestAsync(other, "send", null, rooms[0]);
        await RequestAsync(first, "send", null, rooms[0]);
        await RequestAsync(first, "end", groups[2], rooms[2]);
        var updated = await UnreadAsync(other);
        Assert.Equal(1, updated.GetProperty("all").GetInt32()); // Own send and the evicted entry do not count.
        Assert.Equal([0, 1, 1], updated.GetProperty("private").EnumerateArray().Select(chat => chat.GetProperty("unread").GetInt32()).Order());
        await world.ExecuteAsync("UPDATE portaqor.conversation SET expires_at = now()");
        var expired = await UnreadAsync(other);
        Assert.Empty(expired.GetProperty("private").EnumerateArray());
        Assert.Equal(0, expired.GetProperty("all").GetInt32());
    }

    [Fact]
    public async Task The_unread_budget_is_independent_of_sends_and_requires_a_current_visit()
    {
        await using var world = await StartAsync(limit: 2);
        var ada = Guid.NewGuid();
        using var first = world.Client(ada);
        await UnreadAsync(first, expected: 409);
        await using var a = await world.OpenAsync(ada, Order);
        await a.UntilAsync("ready");
        await UnreadAsync(first);
        await UnreadAsync(first, expected: 429);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", null, id);
    }

    [Fact]
    public async Task A_summary_cannot_join_a_room_or_see_pre_join_counts()
    {
        await using var world = await StartAsync(new ConversationOptions { History = ConversationHistory.SinceJoin, Invitation = ConversationInvitation.JoinOnFirstUse });
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var invited = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", null, room);
        await RequestAsync(first, "send", [right], invited);
        var summary = await UnreadAsync(other);
        Assert.Equal(0, summary.GetProperty("all").GetInt32());
        Assert.Equal(0, Assert.Single(summary.GetProperty("private").EnumerateArray()).GetProperty("unread").GetInt32());
        Assert.Equal(2L, await world.ScalarAsync("SELECT sum(cardinality(participants)) FROM portaqor.conversation"));
        await RequestAsync(other);
        await RequestAsync(other, viewers: [left]);
        await RequestAsync(first, "send", null, room);
        await RequestAsync(first, "send", [right], invited);
        var joined = await UnreadAsync(other);
        Assert.Equal(1, joined.GetProperty("all").GetInt32());
        Assert.Equal(1, Assert.Single(joined.GetProperty("private").EnumerateArray()).GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task A_new_policy_can_hide_one_kind_of_conversation_or_disable_the_key()
    {
        ConversationOptions? rules = new() { History = ConversationHistory.Retained };
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(2, TimeSpan.FromMinutes(1), _ => rules));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var invited = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", null, room);
        await RequestAsync(first, "send", [right], invited);
        rules = new ConversationOptions { History = ConversationHistory.Retained, Audience = ConversationAudience.PrivateOnly };
        var chosen = await UnreadAsync(other);
        Assert.Equal(0, chosen.GetProperty("all").GetInt32());
        Assert.Equal(1, Assert.Single(chosen.GetProperty("private").EnumerateArray()).GetProperty("unread").GetInt32());
        rules = new ConversationOptions { History = ConversationHistory.Retained, Audience = ConversationAudience.EveryoneOnly };
        var common = await UnreadAsync(other);
        Assert.Equal(1, common.GetProperty("all").GetInt32());
        Assert.Empty(common.GetProperty("private").EnumerateArray());
        rules = new ConversationOptions { History = ConversationHistory.SinceJoin };
        var separate = await UnreadAsync(other);
        Assert.Equal(0, separate.GetProperty("all").GetInt32());
        Assert.Empty(separate.GetProperty("private").EnumerateArray());
        rules = new ConversationOptions { MaxViewers = 1 };
        await UnreadAsync(other, expected: 429);
        rules = new ConversationOptions { Audience = ConversationAudience.EveryoneOnly, RequireAllRecipients = true };
        await UnreadAsync(other, expected: 403);
        rules = null;
        await UnreadAsync(other, expected: 403);
    }

    [Fact]
    public async Task Unread_tracking_can_be_disabled()
    {
        await using var world = await StartAsync(new ConversationOptions { TrackUnread = false });
        var ada = Guid.NewGuid();
        await using var a = await world.OpenAsync(ada, Order);
        await a.UntilAsync("ready");
        using var first = world.Client(ada);
        await UnreadAsync(first, expected: 403);
    }

    private static async Task<JsonElement[]> ReadDuringExpiryAsync(EchoWorld world, HttpClient first, HttpClient other, int roomCount)
    {
        // Hold both room and entry row locks. Both hosts must return the last committed counts before rollback.
        await using var connection = new Npgsql.NpgsqlConnection(world.Database);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using var command = new Npgsql.NpgsqlCommand("""
            UPDATE portaqor.conversation SET expires_at = now();
            DELETE FROM portaqor.conversation_entry;
            """, connection);
        Assert.Equal(roomCount * 2, await command.ExecuteNonQueryAsync(Token));
        return await Task.WhenAll(UnreadAsync(first), UnreadAsync(other)).WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    private static async Task<JsonElement> RequestAsync(HttpClient client, string action = "read", Guid[]? viewers = null, Guid? id = null, long? through = null)
    {
        using var response = await client.PostAsJsonAsync("/v1/customers/conversation", new
        {
            scope = "order", key = "a", action, viewers, id, through,
            request = action == "send" ? Guid.NewGuid() : (Guid?)null,
            data = action == "send" ? new { text = "private-text" } : null,
        }, Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} for {action}, {body}");
        return body;
    }

    private static async Task<JsonElement> UnreadAsync(HttpClient client, int expected = 200)
    {
        using var response = await client.PostAsJsonAsync("/v1/customers/conversation/unread", new { scope = "order", key = "a" }, Token);
        Assert.Equal(expected, (int)response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }
}
