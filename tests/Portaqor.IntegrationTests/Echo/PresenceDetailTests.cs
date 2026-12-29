using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>What a page of the tests says about its contact.</summary>
public sealed record Typing([property: MaxLength(900)] string Part, bool IsTyping = false);

/// <summary>What pages say about their contacts, and since when these are there.</summary>
public sealed class PresenceDetailTests(PostgresFixture postgres)
{
    private const string Joined = """presence {"scope":"order","key":"a"}""";

    private static readonly object[] Order = [new { name = "order", key = "a" }];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<EchoWorld> StartAsync(TimeProvider? time = null) => EchoWorld.StartAsync(postgres, time: time, register: p =>
    {
        p.Scope("order").WithoutRecord("A form that shows who does what.").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true).Details<Typing>().LeaveAfter(TimeSpan.FromSeconds(2));
    });

    [Fact]
    public async Task Details_that_one_instance_takes_for_the_stream_of_another_are_read_on_both_and_end_with_the_page()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var watcher = await world.OpenAsync(ben, Order);
        var stream = await world.OpenAsync(ada, Order);
        var page = await PageAsync(stream);
        await watcher.UntilAsync(() => Told(watcher) >= 1, "the arrival");
        await SettleAsync();
        var before = Told(watcher);
        Assert.Equal((null, null), (await DetailsAsync(world, ada), await DetailsAsync(world, ada, second)));

        // The page is connected to the first instance. The load balancer sends this call to the other one.
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "address", isTyping = true }, on: second)).Status);
        await watcher.UntilAsync(() => Told(watcher) == before + 1, "the change");
        Assert.Equal(new Typing("address", IsTyping: true), await DetailsAsync(world, ada));
        Assert.Equal(new Typing("address", IsTyping: true), await DetailsAsync(world, ada, second));
        Assert.Equal(Joined, watcher.Events[^1].ToString());

        // The same again is no news, and null takes it back.
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "address", isTyping = true })).Status);
        await SettleAsync();
        Assert.Equal(before + 1, Told(watcher));
        Assert.Equal(204, (await SetAsync(world, ada, page, null)).Status);
        await watcher.UntilAsync(() => Told(watcher) == before + 2, "the withdrawal");
        Assert.Null(await DetailsAsync(world, ada));

        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "payment" })).Status);
        await stream.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal([ben], (await ViewersAsync(world)).Select(viewer => viewer.ContactId)));
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence_detail")));

        // Pages hear that they should read, and nothing about whom or what.
        Assert.All(watcher.Events.Where(received => received.Event == "presence"), received => Assert.Equal(Joined, received.ToString()));
        Assert.DoesNotContain(ada.ToString("D"), watcher.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payment", watcher.Raw, StringComparison.Ordinal);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence' AND (contact_id IS NOT NULL OR payload IS NOT NULL)"));
    }

    [Theory]
    [InlineData("""{ "part": "a", "role": "admin" }""", "scopes[0].details.role")]
    [InlineData("""{ "isTyping": true }""", "scopes[0].details.part")]
    [InlineData("""{ "part": 5 }""", "scopes[0].details.part")]
    [InlineData("""{ "part": "a", "part": "b" }""", "scopes[0].details.part")]
    [InlineData("\"text\"", "scopes[0].details")]
    [InlineData("[]", "scopes[0].details")]
    public async Task Details_are_checked_like_an_input(string details, string field)
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        await using var stream = await world.OpenAsync(ada, Order);
        var page = await PageAsync(stream);

        var (status, body) = await SetAsync(world, ada, page, JsonElement.Parse(details, new JsonDocumentOptions { AllowDuplicateProperties = true }));

        Assert.Equal((400, "invalid"), (status, body.GetProperty("code").GetString()));
        Assert.Contains(field, body.GetProperty("errors").EnumerateObject().Select(entry => entry.Name));
        Assert.Null(await DetailsAsync(world, ada));
    }

    [Fact]
    public async Task Details_have_a_size_limit_and_a_scope_must_take_them()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        object[] both = [new { name = "order", key = "a" }, new { name = "form", key = "a" }];
        await using var stream = await world.OpenAsync(ada, both);
        var page = await PageAsync(stream);

        // Below the length limit of the field, and above the one of all details.
        Assert.Equal(400, (await SetAsync(world, ada, page, new { part = new string('é', 800) })).Status);
        Assert.Equal(400, (await SetAsync(world, ada, page, new { part = new string('a', 901) })).Status);
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = new string('a', 900) })).Status);
        Assert.Equal(400, (await SetAsync(world, ada, page, new { part = "a" }, name: "form")).Status);
        Assert.Equal(403, (await SetAsync(world, ada, page, new { part = "a" }, name: "unknown")).Status);
        // A stream without such a scope gets no name.
        await using var plain = await world.OpenAsync(ada, [new { name = "form", key = "a" }]);
        await plain.UntilAsync("ready");
        Assert.DoesNotContain("page", plain.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_a_contact_who_follows_the_scope_and_may_do_so_sets_details()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var stream = await world.OpenAsync(ada, Order);
        var page = await PageAsync(stream);

        // Another contact with the name of the page, and the same contact at another key.
        Assert.Equal((409, "conflict"), Refusal(await SetAsync(world, ben, page, new { part = "a" })));
        Assert.Equal((409, "conflict"), Refusal(await SetAsync(world, ada, page, new { part = "a" }, key: "b")));
        world.Rules.Refuse(ada, "order/a");
        Assert.Equal((403, "denied"), Refusal(await SetAsync(world, ada, page, new { part = "a" })));
        world.Rules.Allow(ada, "order/a");
        world.Rules.Refuse(ada);
        Assert.Equal((403, "denied"), Refusal(await SetAsync(world, ada, page, new { part = "a" })));
        world.Rules.Allow(ada);
        world.Rules.Unclear = "order/a";
        Assert.Equal((503, "unavailable"), Refusal(await SetAsync(world, ada, page, new { part = "a" })));
        world.Rules.Unclear = null;
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence_detail"));

        using var visitor = world.Client(null);
        using var answer = await visitor.PostAsJsonAsync("/v1/customers/presence", Body(page, new { part = "a" }), Token);
        Assert.True((int)answer.StatusCode is 401 or 403, $"{answer.StatusCode}");

        static (int, string?) Refusal((int Status, JsonElement Body) answer) => (answer.Status, answer.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Of_two_tabs_the_last_one_counts_and_then_the_other_again()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        var ada = Guid.NewGuid();
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), Order);
        await using var one = await world.OpenAsync(ada, Order);
        var two = await world.OpenAsync(ada, Order, on: second);
        var (first, other) = (await PageAsync(one), await PageAsync(two));
        Assert.NotEqual(first, other);

        await SetAsync(world, ada, first, new { part = "address" });
        await SetAsync(world, ada, other, new { part = "payment" });
        Assert.Equal("payment", (await DetailsAsync(world, ada))?.Part);
        // The first tab lost its connection and sends what its user did before.
        await SetAsync(world, ada, first, new { part = "address" }, age: 60_000);
        Assert.Equal("payment", (await DetailsAsync(world, ada))?.Part);
        await SettleAsync();
        var before = Told(watcher);

        await two.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal("address", (await DetailsAsync(world, ada))?.Part));
        await watcher.UntilAsync(() => Told(watcher) == before + 1, "the change to the other tab");
        Assert.Equal(2, (await ViewersAsync(world)).Count);
    }

    [Fact]
    public async Task Since_stays_the_same_over_a_reload_and_begins_again_after_a_leave()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        var ada = Guid.NewGuid();
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), Order);
        await watcher.UntilAsync("ready");
        var stream = await world.OpenAsync(ada, Order);
        await stream.UntilAsync("ready");
        var since = await SinceAsync();
        Assert.InRange(DateTimeOffset.UtcNow - since, TimeSpan.FromSeconds(-5), TimeSpan.FromSeconds(10));
        await SettleAsync();
        var before = Told(watcher);

        // A second between two pages, and the next one is on the other instance.
        await stream.DisposeAsync();
        await Task.Delay(1000, Token);
        stream = await world.OpenAsync(ada, Order, on: second);
        await stream.UntilAsync("ready");
        Assert.Equal(since, await SinceAsync());
        await SettleAsync();
        await SettleAsync();
        Assert.Equal(since, await SinceAsync());
        Assert.Equal(before, Told(watcher));

        await stream.DisposeAsync();
        await watcher.UntilAsync(() => Told(watcher) == before + 1, "the departure", TimeSpan.FromSeconds(5));
        await using var again = await world.OpenAsync(ada, Order);
        await again.UntilAsync("ready");
        Assert.True(await SinceAsync() > since);

        async Task<DateTimeOffset> SinceAsync() => (await ViewersAsync(world)).Single(viewer => viewer.ContactId == ada).Since;
    }

    [Fact]
    public async Task Details_can_be_small_and_silent_and_ignore_hidden_polls()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("Quiet form").Allow(Rule.SignedIn()).TrackPresence(includeContactIds: true)
                .Details<Typing>(announceChanges: false, maxBytes: 64).PollPresenceFor(TimeSpan.FromSeconds(8), TimeSpan.Zero).LeaveAfter(TimeSpan.Zero));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var hidden = (await world.AskAsync(ben, Order, isHidden: true)).Body;
        Assert.False(hidden.TryGetProperty("page", out _));
        Assert.False(hidden.TryGetProperty("present", out _));
        Assert.Equal(0, await world.System().Live.Presence.CountAsync("order", "a", Token));
        var stream = await world.OpenAsync(ada, Order);
        var page = await PageAsync(stream);
        Assert.Equal(400, (await SetAsync(world, ada, page, new { part = new string('a', 65) })).Status);
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "address" })).Status);
        Assert.Equal("address", (await DetailsAsync(world, ada))?.Part);
        await stream.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Empty(await ViewersAsync(world)), TimeSpan.FromSeconds(2));
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence'"));
        // A foreground poll counts, but the client must pause when this tab becomes hidden.
        var visible = (await world.AskAsync(ben, Order, polling: true)).Body;
        Assert.False(visible.TryGetProperty("present", out _));
        Assert.True(visible.TryGetProperty("page", out _));
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at <= now() + interval '8 seconds' FROM portaqor.live_presence WHERE scope = 'order'")));
    }

    [Fact]
    public async Task Hidden_polling_cannot_extend_details_beyond_thirty_seconds()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        var reply = (await world.AskAsync(ada, Order, isHidden: true)).Body;
        Assert.True(reply.GetProperty("shortLease").GetBoolean());
        var page = reply.GetProperty("page").GetGuid();
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "address" })).Status);
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at <= now() + interval '30 seconds' FROM portaqor.live_presence_detail")));
    }

    [Fact]
    public async Task A_page_that_polls_gets_a_name_and_keeps_its_details_with_it()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        var page = await PollAsync(null);
        Assert.Equal(page, await PollAsync(page));
        Assert.Equal(204, (await SetAsync(world, ada, page, new { part = "address" })).Status);
        await world.ExecuteAsync("UPDATE portaqor.live_presence_detail SET expires_at = now() + interval '3 seconds'");

        Assert.Equal(page, await PollAsync(page));
        await Eventually.PassesAsync(async () => Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at > now() + interval '5 seconds' FROM portaqor.live_presence_detail"))));
        Assert.Equal("address", (await DetailsAsync(world, ada))?.Part);

        async Task<Guid> PollAsync(Guid? known)
        {
            using var client = world.Client(ada);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/events") { Content = JsonContent.Create(new { jobs = Array.Empty<Guid>(), scopes = Order, after = (string?)null }) };
            request.Headers.Accept.ParseAdd(known is null ? "application/json; presence=1" : $"application/json; presence=1; page={known:D}");
            using var response = await client.SendAsync(request, Token);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("page").GetGuid();
        }
    }

    [Fact]
    public async Task Erased_details_do_not_come_back_with_the_next_check()
    {
        var time = new FastTime(10);
        await using var world = await StartAsync(time);
        var ada = Guid.NewGuid();
        await using var stream = await world.OpenAsync(ada, Order);
        await SetAsync(world, ada, await PageAsync(stream), new { part = "address" });
        // No lease outlasts 30 seconds, so nobody is left when the instance is.
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT bool_and(expires_at <= now() + interval '30 seconds') FROM (SELECT expires_at FROM portaqor.live_presence WHERE scope = 'order' UNION ALL SELECT expires_at FROM portaqor.live_presence_detail) l")));
        await world.ExecuteAsync("DELETE FROM portaqor.live_presence_detail");

        await Task.Delay(4000, Token);

        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence_detail"));
        Assert.Null(await DetailsAsync(world, ada));
    }

    /// <summary>During an upgrade. The older instance knows neither the time nor the details.</summary>
    [Fact]
    public async Task A_contact_on_an_older_instance_is_shown_without_details()
    {
        await using var world = await StartAsync();
        var (older, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), Order);
        await watcher.UntilAsync("ready");
        await world.ExecuteAsync(
            """
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            SELECT environment, site, scope, scope_key, $1, $2, now() + interval '1 minute' FROM portaqor.live_presence WHERE scope = 'order' LIMIT 1
            """,
            new NpgsqlParameter { Value = ben }, new NpgsqlParameter { Value = older });

        var viewer = (await ViewersAsync(world)).Single(viewer => viewer.ContactId == ben);
        Assert.Null(viewer.Details);
        Assert.InRange(DateTimeOffset.UtcNow - viewer.Since, TimeSpan.FromSeconds(-5), TimeSpan.FromSeconds(10));
    }

    /// <summary>Two processes, the browser client, and one of the processes is killed.</summary>
    [Fact]
    public async Task Details_of_a_killed_instance_are_gone_within_30_seconds_and_come_back_with_the_page()
    {
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var (first, second) = (await cluster.StartHostAsync(), await cluster.StartHostAsync());
        await using var toFirst = await SwitchProxy.StartAsync(first.Url);
        var (ada, ben) = (cluster.AddContact(), cluster.AddContact());
        object[] form = [new { name = "form", key = "a" }];
        await using var page = LivePage.Start(Settings(toFirst.Url, ada));
        await using var watcher = LivePage.Start(Settings(second.Url, ben));
        await page.UntilAsync("""["ready"]""");
        await watcher.UntilAsync("""["ready"]""");
        await page.CallAsync("setPresence", new { part = "address" });
        await ShowsAsync(TimeSpan.FromSeconds(10), (ada, "address"), (ben, null));

        var write = await cluster.DoAsync(first.Url, ada, "state.set", new { name = "editing", room = "a", entry = "one", status = "here" });
        Assert.Equal(200, write.Status);
        Assert.Equal(1L, await cluster.ScalarAsync<long>("SELECT count(*) FROM portaqor.shared_state WHERE name = 'editing'"));

        // The page finds nobody.
        toFirst.Target = new Uri("http://127.0.0.1:9");
        await first.KillAsync();
        await ShowsAsync(TimeSpan.FromSeconds(31), (ben, null));
        Assert.Equal(0L, await cluster.ScalarAsync<long>("SELECT count(*) FROM portaqor.live_presence_detail WHERE expires_at > now()"));

        await Eventually.PassesAsync(async () => Assert.Equal(0L, await cluster.ScalarAsync<long>("SELECT count(*) FROM portaqor.shared_state WHERE name = 'editing'")), TimeSpan.FromSeconds(15));

        // It sends its details again by itself on the next connection.
        toFirst.Target = second.Url;
        await ShowsAsync(TimeSpan.FromSeconds(45), (ada, "address"), (ben, null));

        LivePageSettings Settings(Uri api, Guid contact) =>
            new(api, "customers", cluster.Portal.Url, cluster.Portal.ClientId, cluster.Portal.SignIn(new PortalContact(contact))) { Scopes = form, StreamAgain = TimeSpan.FromSeconds(2) };

        Task ShowsAsync(TimeSpan within, params (Guid Contact, string? Part)[] expected) => Eventually.PassesAsync(async () =>
        {
            var answer = await cluster.DoAsync(second.Url, ben, "who", new { room = "a", name = "form" });
            var items = JsonElement.Parse(answer.Text).GetProperty("items").EnumerateArray();
            Assert.Equal(expected.OrderBy(viewer => viewer.Contact), items.Select(item => (item.GetProperty("contactId").GetGuid(), item.TryGetProperty("part", out var part) ? part.GetString() : null)).OrderBy(viewer => viewer.Item1));
        }, within);
    }

    private static int Told(PageStream stream) => stream.Events.Count(received => received.Event == "presence");

    private static Task SettleAsync() => Task.Delay(TimeSpan.FromSeconds(2.5), Token);

    private static async Task<Guid> PageAsync(PageStream stream)
    {
        await stream.UntilAsync("ready");
        return Guid.Parse(stream.Events.First(received => received.Event == "ready").Text("page"));
    }

    private static object Body(Guid page, object? details, string name = "order", string key = "a", long age = 0) => new { page, scopes = new[] { new { name, key, details, age } } };

    private static async Task<(int Status, JsonElement Body)> SetAsync(
        EchoWorld world, Guid contact, Guid page, object? details, string name = "order", string key = "a", long age = 0, Product? on = null)
    {
        using var client = world.Client(contact, on: on);
        using var response = await client.PostAsJsonAsync("/v1/customers/presence", Body(page, details, name, key, age), Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        return ((int)response.StatusCode, text.Length > 0 ? JsonElement.Parse(text) : default);
    }

    private static async Task<IReadOnlyList<PresentContact<Typing>>> ViewersAsync(EchoWorld world, Product? on = null) =>
        (await EchoWorld.Call(on ?? world.First, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live.Presence.ViewersAsync<Typing>("order", "a", new(), Token)).Items;

    private static async Task<Typing?> DetailsAsync(EchoWorld world, Guid contact, Product? on = null) => (await ViewersAsync(world, on)).Single(viewer => viewer.ContactId == contact).Details;
}
