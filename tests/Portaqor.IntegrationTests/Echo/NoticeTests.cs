using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Page notifications and public site notices on two API instances with one database.</summary>
public sealed class NoticeTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly Guid _sender = Guid.CreateVersion7();
    private readonly Guid _reader = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A notice goes to every contact of the site. Give each test its own history.
    private EchoWorld World { get; set; } = null!;

    private Product Second { get; set; } = null!;

    public async ValueTask InitializeAsync()
    {
        World = await EchoWorld.StartAsync(postgres);
        Second = await World.AddInstanceAsync();
    }

    public ValueTask DisposeAsync() => World.DisposeAsync();

    private object[] Scopes => [new { name = "topic", key = _key }];

    [Fact]
    public async Task Only_other_contacts_following_this_page_get_its_message_even_on_replay()
    {
        var denied = Guid.CreateVersion7();
        World.Rules.Refuse(denied, $"topic/{_key}");
        await using var sending = await World.OpenAsync(_sender, Scopes);
        await using var tab = await World.OpenAsync(_sender, Scopes, on: Second);
        await using var reading = await World.OpenAsync(_reader, Scopes, on: Second);
        await using var other = await World.OpenAsync(_reader, [new { name = "topic", key = $"other-{_key}" }]);
        await using var refused = await World.OpenAsync(denied, Scopes);
        await using var elsewhere = await World.OpenAsync(_reader, Scopes, site: "partners");
        foreach (var page in new[] { sending, tab, reading, other, refused, elsewhere }) await page.UntilAsync("ready");
        var before = sending.Position;

        var call = World.Call(_sender);
        await call.Live.SendToOthersAsync("topic", _key, new Comment("opened"), Token);
        await call.Live.ChangedAsync("topic", _key, Token);
        await World.System("customers", "partners").Live.BroadcastAsync(new Maintenance(15), Token);

        var opened = $$$"""message {"type":"comment.added","scope":"topic","key":"{{{_key}}}","data":{"text": "opened", "number": 0}}""";
        var changed = $$"""changed {"scope":"topic","key":"{{_key}}"}""";
        const string Notice = """message {"type":"maintenance","data":{"minutes": 15}}""";
        await reading.ShowsAsync(opened, changed, Notice);
        await sending.ShowsAsync(changed, Notice);
        await tab.ShowsAsync(changed, Notice);
        foreach (var page in new[] { other, refused, elsewhere }) await page.ShowsAsync(Notice);

        await using var again = await World.OpenAsync(_reader, Scopes, after: before);
        await using var self = await World.OpenAsync(_sender, Scopes, after: before, on: Second);
        await again.ShowsAsync(opened, changed, Notice);
        await self.ShowsAsync(changed, Notice);
        Assert.Equal(["comment.added", "maintenance"], Types((await World.AskAsync(_reader, Scopes, after: before)).Body));
        Assert.Equal(["maintenance"], Types((await World.AskAsync(_sender, Scopes, after: before)).Body));
        Assert.Equal(["maintenance"], Types((await World.AskAsync(denied, Scopes, after: before)).Body));
    }

    [Fact]
    public async Task Only_the_senders_authorized_tabs_on_the_same_key_get_the_marker_live_replayed_or_polled()
    {
        await using var sending = await World.OpenAsync(_sender, Scopes);
        await using var tab = await World.OpenAsync(_sender, Scopes, on: Second);
        await using var other = await World.OpenAsync(_reader, Scopes, on: Second);
        await using var wrong = await World.OpenAsync(_sender, [new { name = "topic", key = $"other-{_key}" }]);
        await using var idle = await World.OpenAsync(_sender);
        await using var elsewhere = await World.OpenAsync(_sender, Scopes, site: "partners");
        foreach (var page in new[] { sending, tab, other, wrong, idle, elsewhere }) await page.UntilAsync("ready");
        var before = sending.Position;
        var visit = Guid.CreateVersion7();
        await World.Call(_sender).Live.SendToSelfAsync("topic", _key, new Visit(visit), Token);
        await World.System("customers", "partners").Live.BroadcastAsync(new Maintenance(15), Token);

        var marker = $$$"""message {"type":"visit.started","scope":"topic","key":"{{{_key}}}","data":{"visitId": "{{{visit}}}"}}""";
        const string Notice = """message {"type":"maintenance","data":{"minutes": 15}}""";
        await using var ownReplay = await World.OpenAsync(_sender, Scopes, after: before, on: Second);
        await using var otherReplay = await World.OpenAsync(_reader, Scopes, after: before);
        foreach (var page in new[] { sending, tab, ownReplay }) await page.ShowsAsync(marker, Notice);
        foreach (var page in new[] { other, wrong, idle, elsewhere, otherReplay })
        {
            await page.ShowsAsync(Notice);
            AssertPrivate(page.Raw);
        }

        var own = (await World.AskAsync(_sender, Scopes, after: before, on: Second)).Body;
        Assert.Equal(["visit.started", "maintenance"], Types(own));
        Assert.Equal(visit, own.GetProperty("events")[0].GetProperty("data").GetProperty("data").GetProperty("visitId").GetGuid());
        var reader = (await World.AskAsync(_reader, Scopes, after: before)).Body;
        Assert.Equal(["maintenance"], Types(reader));
        AssertPrivate(reader.GetRawText());
        World.Rules.Refuse(_sender, $"topic/{_key}");
        await using var refused = await World.OpenAsync(_sender, Scopes, after: before);
        await refused.ShowsAsync(Notice);
        Assert.Equal(["maintenance"], Types((await World.AskAsync(_sender, Scopes, after: before)).Body));

        void AssertPrivate(string response)
        {
            Assert.DoesNotContain(visit.ToString(), response, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_sender.ToString(), response, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Broadcasts_reach_message_only_and_job_streams_within_the_site_once()
    {
        var job = Guid.CreateVersion7();
        World.Rules.AddJob(job, "customers", _reader);
        await using var messages = await World.OpenAsync(_sender);
        await using var jobs = await World.OpenAsync(_reader, jobs: [job], on: Second);
        await using var mixed = await World.OpenAsync(_reader, Scopes, [job]);
        await using var partners = await World.OpenAsync(_reader, site: "partners", on: Second);
        await using var shop = await World.OpenAsync(_reader, site: "shop");
        foreach (var page in new[] { messages, jobs, mixed, partners, shop }) await page.UntilAsync("ready");
        var before = messages.Position;
        await World.Call(_sender).Live.BroadcastAsync(new Maintenance(20), Token);
        await World.System("partners").Live.BroadcastAsync(new Maintenance(10), Token);
        await World.System("shop").Live.BroadcastAsync(new Maintenance(5), Token);

        const string First = """message {"type":"maintenance","data":{"minutes": 20}}""";
        foreach (var page in new[] { messages, jobs, mixed }) await page.ShowsAsync(First);
        await partners.ShowsAsync("""message {"type":"maintenance","data":{"minutes": 10}}""");
        await shop.ShowsAsync("""message {"type":"maintenance","data":{"minutes": 5}}""");
        await using var newPage = await World.OpenAsync(_reader, on: Second);
        await newPage.UntilAsync("ready");
        await World.System().Live.BroadcastAsync(new Maintenance(1), Token);
        const string Last = """message {"type":"maintenance","data":{"minutes": 1}}""";
        foreach (var page in new[] { messages, jobs, mixed }) await page.ShowsAsync(First, Last);
        await newPage.ShowsAsync(Last);
        Assert.Equal(["maintenance", "maintenance"], Types((await World.AskAsync(_reader, after: before)).Body));
        Assert.Empty(Types((await World.AskAsync(_reader)).Body));
        World.Rules.Refuse(_reader);
        Assert.Equal(403, (await World.AskAsync(_reader, after: before)).Status);
    }

    [Fact]
    public async Task Visitors_need_their_own_job_and_lose_notices_when_access_ends()
    {
        var job = Guid.CreateVersion7();
        var key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        World.Rules.AddJob(job, "customers", RequestKeys.HashOfVisitor(key));
        using var client = World.Client(null, on: Second);
        await using var stream = await PageStream.OpenAsync(client, "customers", new { jobs = new[] { job } }, key);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        await World.System().Live.BroadcastAsync(new Maintenance(2), Token);
        await stream.ShowsAsync("""message {"type":"maintenance","data":{"minutes": 2}}""");
        Assert.Equal(["maintenance"], Types(await PollAsync()));
        World.Rules.RemoveJob(job);
        Assert.Empty(Types(await PollAsync()));

        async Task<JsonElement> PollAsync() => (await World.AskAsync(null, jobs: [job], jobKey: key, after: before, on: Second)).Body;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_limits_count_only_messages_the_contact_can_receive(bool selfOnly)
    {
        var sender = selfOnly ? _reader : _sender;
        var before = (await World.AskAsync(_reader)).Body.GetProperty("position").GetString();
        var live = World.Call(sender).Live;
        var huge = new string('x', 70_000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToOthersAsync("topic", _key, new Comment(huge), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToSelfAsync("topic", _key, new Comment(huge), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.BroadcastAsync(new PublicNotice(huge), Token));

        var message = new Comment(new string('x', 60_000));
        for (var index = 0; index < 18; index++)
        {
            if (selfOnly) await live.SendToSelfAsync("topic", _key, message, Token);
            else await live.SendToOthersAsync("topic", _key, message, Token);
        }

        await live.BroadcastAsync(new Maintenance(4), Token);
        await Eventually.PassesAsync(async () =>
        {
            var excluded = (await World.AskAsync(_sender, Scopes, after: before)).Body;
            Assert.Null(excluded.GetProperty("reset").GetString());
            Assert.Equal(["maintenance"], Types(excluded));
        });

        // The other reader missed over a megabyte. No partial history, even for the small notice.
        var missed = (await World.AskAsync(_reader, Scopes, after: before)).Body;
        Assert.Equal("position", missed.GetProperty("reset").GetString());
        Assert.Empty(Types(missed));
        await using var again = await World.OpenAsync(_reader, Scopes, after: before);
        await again.UntilAsync("reset");
        await live.BroadcastAsync(new Maintenance(3), Token);
        await again.ShowsAsync("""reset {"reason":"position"}""", """message {"type":"maintenance","data":{"minutes": 3}}""");
    }

    [Fact]
    public async Task A_handler_cannot_expand_the_registered_audience_or_skip_the_scope_check()
    {
        var live = World.Call(_sender).Live;
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.BroadcastAsync(new Greeting("private"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.BroadcastAsync(new Comment("scoped"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToContactAsync(_reader, new Maintenance(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("topic", _key, new Maintenance(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => World.System().Live.SendToOthersAsync("topic", _key, new Comment("system"), Token));
        var visitor = EchoWorld.Call(World.First, new Originator(OriginatorKind.Visitor), "customers");
        var marker = new Visit(Guid.CreateVersion7());
        var missing = EchoWorld.Call(World.First, new Originator(OriginatorKind.Contact), "customers");
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.Live.SendToSelfAsync("topic", _key, marker, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => World.System().Live.SendToSelfAsync("topic", _key, marker, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => visitor.Live.SendToSelfAsync("topic", _key, marker, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToSelfAsync("topic", _key, new Greeting("contact"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToSelfAsync("topic", _key, new Maintenance(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToSelfAsync("case", Guid.CreateVersion7(), marker, Token));
        var denied = await Assert.ThrowsAsync<PortaqorException>(() => visitor.Live.BroadcastAsync(new Maintenance(1), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
        World.Rules.Refuse(_sender, $"topic/{_key}");
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => live.SendToOthersAsync("topic", _key, new Comment("refused"), Token));
        Assert.Equal(ErrorCode.Denied, refusal.Code);
        var refusedMarker = await Assert.ThrowsAsync<PortaqorException>(() => live.SendToSelfAsync("topic", _key, marker, Token));
        Assert.Equal(ErrorCode.Denied, refusedMarker.Code);
        World.Rules.IsDown = true;
        try
        {
            var unavailable = await Assert.ThrowsAsync<PortaqorException>(() => World.Call(_reader).Live.SendToOthersAsync("topic", _key, new Comment("unknown"), Token));
            Assert.Equal(ErrorCode.Unavailable, unavailable.Code);
            var heldMarker = await Assert.ThrowsAsync<PortaqorException>(() => World.Call(_reader).Live.SendToSelfAsync("topic", _key, marker, Token));
            Assert.Equal(ErrorCode.Unavailable, heldMarker.Code);
        }
        finally
        {
            World.Rules.IsDown = false;
        }
    }

    private static IEnumerable<string?> Types(JsonElement body) => body.GetProperty("events").EnumerateArray()
        .Where(item => item.GetProperty("event").GetString() == "message")
        .Select(item => item.GetProperty("data").GetProperty("type").GetString());
}
