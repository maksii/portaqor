using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>One notification per authorized stream, under live delivery, replay and polling.</summary>
public sealed class AudienceTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid _reader = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();

    [Fact]
    public async Task Overlapping_roles_and_contacts_deliver_one_message_on_each_tab_and_never_reveal_the_audience()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        var byRole = Guid.CreateVersion7();
        var byContact = Guid.CreateVersion7();
        world.Rules.Roles[_reader] = ["A", "B"];
        world.Rules.Roles[byRole] = ["B"];
        world.Rules.Roles[_other] = ["a"];
        await using var first = await world.OpenAsync(_reader);
        await using var tab = await world.OpenAsync(_reader, on: second);
        await using var role = await world.OpenAsync(byRole);
        await using var contact = await world.OpenAsync(byContact);
        await using var excluded = await world.OpenAsync(_other);
        await using var partner = await world.OpenAsync(_reader, site: "partners");
        await using var shop = await world.OpenAsync(_reader, site: "shop");
        foreach (var page in new[] { first, tab, role, contact, excluded, partner, shop }) await page.UntilAsync("ready");
        var before = first.Position;
        string[] names = ["A", "B", "A"];
        Guid[] ids = [_reader, _reader, byContact];
        var audience = new LiveAudience(names, ids);
        names[1] = "a";
        ids[2] = _other;
        await world.System().Live.SendAsync(audience, new Greeting("deadline"), Token);
        await world.System("customers", "partners").Live.BroadcastAsync(new Maintenance(3), Token);
        await world.System("shop").Live.BroadcastAsync(new Maintenance(3), Token);
        const string Message = """message {"type":"greeting","data":{"text": "deadline"}}""";
        const string End = """message {"type":"maintenance","data":{"minutes": 3}}""";
        foreach (var page in new[] { first, tab, role, contact }) await page.ShowsAsync(Message, End);
        foreach (var page in new[] { excluded, partner, shop }) await page.ShowsAsync(End);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'audience'"));
        await using var again = await world.OpenAsync(_reader, on: second, after: before);
        await again.ShowsAsync(Message, End);
        Assert.Equal(["greeting", "maintenance"], Types((await world.AskAsync(byRole, after: before)).Body));
        world.Rules.Roles[byRole] = [];
        Assert.Equal(["maintenance"], Types((await world.AskAsync(byRole, after: before)).Body));
        await using var revoked = await world.OpenAsync(byRole, after: before);
        await revoked.ShowsAsync(End);
    }

    [Fact]
    public async Task Even_a_named_contact_needs_the_scope_on_the_right_page_and_site()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        object[] scopes = [new { name = "shared", key = "page" }, new { name = "shared", key = "page" }];
        world.Rules.Roles[_reader] = ["Reviewer"];
        world.Rules.Refuse(_other, "shared/page");
        await using var allowed = await world.OpenAsync(_reader, scopes);
        await using var denied = await world.OpenAsync(_other, scopes);
        await using var elsewhere = await world.OpenAsync(_reader, scopes, site: "partners");
        await using var idle = await world.OpenAsync(_reader, [new { name = "shared", key = "another" }]);
        foreach (var page in new[] { allowed, denied, elsewhere, idle }) await page.UntilAsync("ready");
        var before = allowed.Position;
        var live = world.Call(Guid.CreateVersion7()).Live;
        await live.SendAsync("shared", "page", new LiveAudience(contacts: [_reader, _other]), new Presence("contact"), Token);
        await live.SendAsync("shared", "page", new LiveAudience(roles: ["Reviewer"]), new Presence("role"), Token);
        await world.System("customers", "partners").Live.BroadcastAsync(new Maintenance(1), Token);
        const string Contact = """message {"type":"shared.note","scope":"shared","key":"page","data":{"status": "contact"}}""";
        const string Role = """message {"type":"shared.note","scope":"shared","key":"page","data":{"status": "role"}}""";
        const string End = """message {"type":"maintenance","data":{"minutes": 1}}""";
        await allowed.ShowsAsync(Contact, Role, End);
        foreach (var page in new[] { denied, elsewhere, idle }) await page.ShowsAsync(End);
        await using var replay = await world.OpenAsync(_reader, scopes, after: before);
        await replay.ShowsAsync(Contact, Role, End);
        Assert.Equal(["shared.note", "shared.note", "maintenance"], Types((await world.AskAsync(_reader, scopes, after: before)).Body));
        world.Rules.Refuse(_reader, "shared/page");
        Assert.Equal(["maintenance"], Types((await world.AskAsync(_reader, scopes, after: before)).Body));
        await using var revoked = await world.OpenAsync(_reader, scopes, after: before);
        await revoked.ShowsAsync(End);
    }

    [Fact]
    public async Task Filtering_precedes_the_replay_limit()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var before = (await world.AskAsync(_reader)).Body.GetProperty("position").GetString();
        var live = world.System().Live;
        var audience = new LiveAudience(["A"], [_other]);
        var large = new Greeting(new string('x', 60_000));
        for (var index = 0; index < 18; index++) await live.SendAsync(audience, large, Token);
        await live.SendAsync(new LiveAudience(contacts: [_reader]), new Greeting("mine"), Token);
        await Eventually.PassesAsync(async () => Assert.Equal(["greeting"], Types((await world.AskAsync(_reader, after: before)).Body)));
        Assert.Equal("position", (await world.AskAsync(_other, after: before)).Body.GetProperty("reset").GetString());
        await using var replay = await world.OpenAsync(_reader, after: before);
        await replay.ShowsAsync("""message {"type":"greeting","data":{"text": "mine"}}""");
    }

    [Theory]
    [InlineData(true, 401)]
    [InlineData(false, 503)]
    public async Task A_slow_poll_cannot_replay_after_the_token_or_access_grant_expires(bool tokenExpires, int status)
    {
        var clock = new PollClock();
        await using var world = await EchoWorld.StartAsync(postgres, time: clock, oneSite: true);
        world.Rules.Roles[_reader] = ["A"];
        var before = (await world.AskAsync(_reader)).Body.GetProperty("position").GetString();
        await world.System().Live.SendAsync(new LiveAudience(["A"]), new Greeting("private"), Token);
        await Eventually.PassesAsync(async () => Assert.Equal(["greeting"], Types((await world.AskAsync(_reader, after: before)).Body)));

        if (tokenExpires) world.First.Site.Portal.TokenLifetime = TimeSpan.FromSeconds(15);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Rules.Gate = answer.Task;
        var poll = world.AskAsync(_reader, [new { name = "topic", key = "page" }], after: before, polling: true);
        try
        {
            await Eventually.TrueAsync(() => !world.Rules.Questions.IsEmpty);
            clock.Advance(tokenExpires ? 20 : 31);
        }
        finally
        {
            answer.TrySetResult();
        }

        var response = await poll;
        Assert.Equal(status, response.Status);
        Assert.False(response.Body.TryGetProperty("events", out _));
        Assert.False(response.Body.TryGetProperty("position", out _));
        Assert.Equal(["greeting"], Types((await world.AskAsync(_reader, after: before)).Body));
    }

    private sealed class PollClock : TimeProvider
    {
        private int _seconds;

        public void Advance(int seconds) => Volatile.Write(ref _seconds, seconds);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddSeconds(Volatile.Read(ref _seconds));

        public override long GetTimestamp() => base.GetTimestamp() + Volatile.Read(ref _seconds) * TimestampFrequency;
    }

    [Fact]
    public async Task An_audience_does_not_skip_the_senders_permissions_or_message_registration()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var audience = new LiveAudience(["A"]);
        var live = world.Call(_reader).Live;
        var visitor = EchoWorld.Call(world.First, new Originator(OriginatorKind.Visitor), "customers").Live;
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync(audience, new Comment("no"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync(audience, new Maintenance(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("topic", "key", audience, new Greeting("no"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync(audience, new Greeting(new string('x', 66_000)), Token));
        var denied = await Assert.ThrowsAsync<PortaqorException>(() => visitor.SendAsync(audience, new Greeting("no"), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
        world.Rules.Refuse(_reader, "topic/key");
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() => live.SendAsync("topic", "key", audience, new Comment("no"), Token));
        Assert.Equal(ErrorCode.Denied, refusal.Code);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'audience'"));
    }

    private static IEnumerable<string?> Types(JsonElement body) => body.GetProperty("events").EnumerateArray()
        .Select(item => item.GetProperty("data").GetProperty("type").GetString());
}
