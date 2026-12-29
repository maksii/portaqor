using System.Net.Http.Json;
using System.Text.Json;
using Portaqor.Echo;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationReturnTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_three_minute_navigation_preserves_private_membership_on_another_instance_but_does_not_extend_details_or_authorize_requests()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: p =>
            p.Scope("order").WithoutRecord("A shared desk.").Allow(Rule.SignedIn())
                .TrackPresence(includeContactIds: true).Details<Typing>().Conversations<Comment>(5, TimeSpan.FromMinutes(10))
                .LeaveAfter(TimeSpan.FromMinutes(5)));
        var second = await world.AddInstanceAsync();
        object[] order = [new { name = "order", key = "a" }];
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, order);
        var b = await world.OpenAsync(ben, order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: second);
        var me = (await RequestAsync(first, new { scope = "order", key = "a", action = "read" })).GetProperty("me").GetGuid();
        var viewer = (await RequestAsync(other, new { scope = "order", key = "a", action = "read" })).GetProperty("me").GetGuid();
        var page = Guid.Parse(b.Events.First(received => received.Event == "ready").Text("page"));
        using var detail = await other.PostAsJsonAsync("/v1/customers/presence",
            new { page, scopes = new[] { new { name = "order", key = "a", details = new { part = "typing" } } } }, Token);
        Assert.Equal(204, (int)detail.StatusCode);
        var room = (await RequestAsync(first, new { scope = "order", key = "a", action = "open", viewers = new[] { viewer } })).GetProperty("id").GetGuid();
        await RequestAsync(first, new { scope = "order", key = "a", action = "send", viewers = new[] { viewer }, id = room, request = Guid.NewGuid(), data = new { text = "earlier" } });

        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT bool_and(expires_at <= now() + interval '30 seconds') FROM portaqor.live_presence")));
        // Closing one tab cannot turn the other tab's current grant into a five-minute lease.
        var tab = await world.OpenAsync(ben, order);
        await tab.UntilAsync("ready");
        var version = await world.ScalarAsync("SELECT xmin::text FROM portaqor.live_presence_detail WHERE page_id = $1", Parameters.Id(page));
        await b.DisposeAsync();
        await Eventually.TrueAsync(async () => !Equals(version, await world.ScalarAsync("SELECT xmin::text FROM portaqor.live_presence_detail WHERE page_id = $1", Parameters.Id(page))));
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT bool_and(expires_at <= now() + interval '30 seconds') FROM portaqor.live_presence")));

        await tab.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.True(Assert.IsType<bool>(await world.ScalarAsync(
            "SELECT expires_at BETWEEN now() + interval '4 minutes' AND now() + interval '5 minutes' FROM portaqor.live_presence WHERE contact_id = $1", Parameters.Id(ben)))));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence_detail WHERE expires_at > now() + interval '30 seconds'"));

        // Simulate three minutes passing on the closed lease and idle deadline.
        await world.ExecuteAsync("UPDATE portaqor.live_presence SET expires_at = expires_at - interval '3 minutes' WHERE contact_id = $1", Parameters.Id(ben));
        await world.ExecuteAsync("UPDATE portaqor.conversation SET expires_at = expires_at - interval '3 minutes'");
        await world.SweepAsync();
        await using var again = await world.OpenAsync(ben, order, on: second);
        await again.UntilAsync("ready");
        var read = new { scope = "order", key = "a", action = "read", viewers = new[] { me } };
        var answer = await RequestAsync(other, read);
        Assert.Equal(viewer, answer.GetProperty("me").GetGuid());
        Assert.Equal(room, answer.GetProperty("id").GetGuid());
        Assert.Equal("earlier", Assert.Single(answer.GetProperty("entries").EnumerateArray()).GetProperty("data").GetProperty("text").GetString());

        world.Rules.Refuse(ben, "order/a");
        using var denied = await other.PostAsJsonAsync("/v1/customers/conversation", read, Token);
        Assert.Equal(403, (int)denied.StatusCode);
    }

    private static async Task<JsonElement> RequestAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/v1/customers/conversation", body, Token);
        Assert.Equal(200, (int)response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }
}
