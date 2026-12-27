using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Who gets which event. The clock runs 20 times faster, because access is checked every 30 seconds.</summary>
public sealed class AccessTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const int Factor = 20;
    private readonly FastTime _time = new(Factor);
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");
    private EchoWorld _world = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private object[] Scopes => [new { name = "topic", key = _key }];

    // A slow test machine must not look like a slow page.
    public async ValueTask InitializeAsync() =>
        _world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:01:00", ["Portaqor:Live:StreamDuration"] = "00:30:00" }, _time);

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task Ten_tabs_of_one_contact_ask_once_in_thirty_seconds()
    {
        var opened = _time.GetTimestamp();
        var tabs = new List<PageStream>();
        for (var tab = 0; tab < 10; tab++) tabs.Add(await _world.OpenAsync(_contact, [.. Scopes, new { name = "topic", key = $"tab-{tab}" }]));
        foreach (var tab in tabs) await tab.UntilAsync("ready");
        // Each tab asks once when it opens. The first check of the contact comes at a random time, so perhaps already now.
        Assert.InRange(_world.Rules.Questions.Count, 10, 10 + MostChecks(opened));
        _world.Rules.Questions.Clear();
        var began = _time.GetTimestamp();

        await WaitAsync(100);
        // A machine that stood still for a while asks late.
        await Eventually.TrueAsync(() => _world.Rules.Questions.Count(question => question.Contact == _contact) >= 3, TimeSpan.FromSeconds(30), "the checks of the contact");

        var questions = _world.Rules.Questions.Where(question => question.Contact == _contact).ToList();
        Assert.InRange(questions.Count, 3, MostChecks(began));
        // Every topic once, although ten tabs follow the first one.
        Assert.All(questions, question => Assert.Equal(11, question.Scopes.Length));
        Assert.All(questions, question => Assert.Equal(11, question.Scopes.Distinct().Count()));
        Assert.All(questions, question => Assert.True(question.MaxAge <= TimeSpan.FromSeconds(30)));
        foreach (var tab in tabs) await tab.DisposeAsync();

        int MostChecks(long since) => 1 + (int)(_time.GetElapsedTime(since) / Portaqor.Echo.LiveStreams.CheckEvery);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("contact")]
    [InlineData("job")]
    public async Task Lost_access_ends_the_stream_within_sixty_seconds(string what)
    {
        var job = Guid.CreateVersion7();
        _world.Rules.AddJob(job, "customers", _contact);
        await using var stream = await _world.OpenAsync(_contact, Scopes, [job]);
        await using var other = await _world.OpenAsync(Guid.CreateVersion7(), Scopes);
        await stream.UntilAsync("ready");
        await other.UntilAsync("ready");
        await _world.ChangeAsync(_key);
        await stream.UntilAsync("changed");

        if (what == "scope") _world.Rules.Refuse(_contact, $"topic/{_key}");
        else if (what == "contact") _world.Rules.Refuse(_contact);
        else _world.Rules.RemoveJob(job);
        var lostAt = _time.GetTimestamp();
        while (!stream.HasEnded && _time.GetElapsedTime(lostAt) < TimeSpan.FromSeconds(70)) await Task.Delay(10, Token);
        var took = _time.GetElapsedTime(lostAt);
        await _world.ChangeAsync(_key);

        Assert.True(stream.HasEnded, "The stream is still open.");
        Assert.True(took < TimeSpan.FromSeconds(60), $"It took {took}.");
        Assert.Equal("""end {"reason":"permission"}""", stream.Events[^1].ToString());
        // Whoever may still see the topic keeps the stream.
        await other.UntilAsync(() => other.Events.Count(received => received.Event == "changed") == 2, "both events");
        Assert.False(other.HasEnded);
    }

    [Theory]
    [InlineData("away")]
    [InlineData("hanging")]
    [InlineData("broken")]
    public async Task While_nobody_can_check_access_events_wait_and_then_all_arrive(string state)
    {
        await using var stream = await _world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        var gate = new TaskCompletionSource();
        if (state == "away") _world.Rules.IsDown = true;
        else if (state == "broken") _world.Rules.Error = new InvalidOperationException("secret-text-of-the-rule");
        else _world.Rules.Gate = gate.Task;
        // The last answer counts for 30 seconds.
        await WaitAsync(35);

        for (var number = 1; number <= 3; number++) await _world.System().Live.SendAsync("topic", _key, new Comment("held", number), Token);
        await WaitAsync(15);
        Assert.DoesNotContain(stream.Events, received => received.Event == "message");
        Assert.False(stream.HasEnded);

        _world.Rules.IsDown = false;
        _world.Rules.Error = null;
        gate.SetResult();
        await stream.UntilAsync(() => stream.Events.Count(received => received.Event == "message") == 3, "the three held events");
        await _world.ChangeAsync(_key);
        await stream.UntilAsync("changed");
        Assert.Equal([1, 2, 3], Numbers(stream));
        Assert.DoesNotContain("secret-text", stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Broadcasts_wait_for_contact_eligibility_and_stop_on_revocation()
    {
        await using var page = await _world.OpenAsync(_contact);
        await page.UntilAsync("ready");
        var before = page.Position;
        _world.Rules.IsDown = true;
        await WaitAsync(35);
        await _world.System().Live.BroadcastAsync(new Maintenance(10), Token);
        await WaitAsync(15);
        Assert.Single(page.Events);
        Assert.Equal(503, (await _world.AskAsync(_contact, after: before)).Status);
        _world.Rules.IsDown = false;
        await page.ShowsAsync("""message {"type":"maintenance","data":{"minutes": 10}}""");
        _world.Rules.Refuse(_contact);
        await page.UntilAsync("end");
        Assert.Equal("""end {"reason":"permission"}""", page.Events[^1].ToString());
        Assert.Equal(403, (await _world.AskAsync(_contact, after: before)).Status);
    }

    [Fact]
    public async Task Losing_a_visitor_job_ends_its_open_stream_and_stops_site_notices()
    {
        var job = Guid.CreateVersion7();
        var key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _world.Rules.AddJob(job, "customers", RequestKeys.HashOfVisitor(key));
        using var client = _world.Client(null);
        await using var visitor = await PageStream.OpenAsync(client, "customers", new { jobs = new[] { job } }, key);
        await using var contact = await _world.OpenAsync(_contact);
        await visitor.UntilAsync("ready");
        await contact.UntilAsync("ready");
        await _world.System().Live.BroadcastAsync(new Maintenance(10), Token);
        const string First = """message {"type":"maintenance","data":{"minutes": 10}}""";
        await visitor.ShowsAsync(First);
        await contact.ShowsAsync(First);

        _world.Rules.RemoveJob(job);
        await visitor.UntilAsync(() => visitor.HasEnded, "the visitor stream to close", TimeSpan.FromSeconds(60.0 / Factor));
        await _world.System().Live.BroadcastAsync(new Maintenance(5), Token);
        await contact.ShowsAsync(First, """message {"type":"maintenance","data":{"minutes": 5}}""");
        await visitor.ShowsAsync(First, """end {"reason":"permission"}""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_private_marker_and_other_openings_stay_in_scope_order_under_independent_permission_checks(bool holdContact)
    {
        _world.Rules.HoldContact = holdContact;
        _world.Rules.HoldScopes = !holdContact;
        await using var page = await _world.OpenAsync(_contact, Scopes);
        await page.UntilAsync("ready");
        var before = page.Position;
        var visit = Guid.CreateVersion7();
        // Queue a message on the held topic before sending one on the allowed topic.
        Task GreetAsync() => _world.System().Live.SendToContactAsync(_contact, new Greeting("contact"), Token);
        if (holdContact) await GreetAsync();
        await _world.Call(_contact).Live.SendToSelfAsync("topic", _key, new Visit(visit), Token);
        await _world.Call(Guid.CreateVersion7()).Live.SendToOthersAsync("topic", _key, new Comment("opened"), Token);
        if (!holdContact) await GreetAsync();

        var marker = $$$"""message {"type":"visit.started","scope":"topic","key":"{{{_key}}}","data":{"visitId": "{{{visit}}}"}}""";
        var opened = $$$"""message {"type":"comment.added","scope":"topic","key":"{{{_key}}}","data":{"text": "opened", "number": 0}}""";
        const string GreetingText = """message {"type":"greeting","data":{"text": "contact"}}""";
        await CheckHeldAsync(page);
        await using var again = await _world.OpenAsync(_contact, Scopes, after: before);
        await CheckHeldAsync(again);

        _world.Rules.HoldContact = _world.Rules.HoldScopes = false;
        foreach (var stream in new[] { page, again })
        {
            if (holdContact) await stream.ShowsAsync(marker, opened, GreetingText);
            else await stream.ShowsAsync(GreetingText, marker, opened);
        }

        async Task CheckHeldAsync(PageStream stream)
        {
            if (holdContact) await stream.ShowsAsync(marker, opened);
            else await stream.ShowsAsync(GreetingText);
            Assert.NotNull(before);
            Assert.Equal(before, stream.Position);
        }
    }

    [Fact]
    public async Task Audience_messages_already_delivered_are_not_repeated_when_two_holds_end_together()
    {
        _world.Rules.HoldScopes = true;
        await using var stream = await _world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        var live = _world.System().Live;
        var audience = new LiveAudience(contacts: [_contact]);
        await live.SendAsync("topic", _key, audience, new Comment("held"), Token);
        await live.SendAsync(audience, new Greeting("first"), Token);
        await stream.UntilAsync("message");
        const string First = """message {"type":"greeting","data":{"text": "first"}}""";
        await stream.ShowsAsync(First);
        _world.Rules.IsDown = true;
        _world.Rules.HoldScopes = false;
        await WaitAsync(40);
        await live.SendAsync(audience, new Greeting("second"), Token);
        _world.Rules.IsDown = false;
        await stream.UntilAsync(() => stream.Raw.Contains("second", StringComparison.Ordinal), "the second greeting");
        await stream.ShowsAsync(First, $$$"""message {"type":"comment.added","scope":"topic","key":"{{{_key}}}","data":{"text": "held", "number": 0}}""",
            """message {"type":"greeting","data":{"text": "second"}}""");
    }

    [Fact]
    public async Task A_scoped_audience_waits_for_contact_access_and_uses_the_roles_on_recovery()
    {
        _world.Rules.HoldContact = true;
        _world.Rules.Roles[_contact] = ["A"];
        await using var stream = await _world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        var live = _world.System().Live;
        await live.SendAsync("topic", _key, new LiveAudience(["A"]), new Comment("old", 1), Token);
        await live.SendAsync("topic", _key, new LiveAudience(["B"]), new Comment("new", 2), Token);
        await live.SendAsync("topic", _key, new LiveAudience(contacts: [_contact]), new Comment("contact", 3), Token);
        await live.SendAsync("topic", _key, new Comment("ordinary", 4), Token);
        await stream.UntilAsync(() => Numbers(stream).Contains(4), "the ordinary message");
        Assert.Equal([4], Numbers(stream));
        Assert.Null(stream.Events[^1].Id);
        _world.Rules.Roles[_contact] = ["B"];
        _world.Rules.HoldContact = false;
        await stream.UntilAsync(() => Numbers(stream).Contains(3), "the direct message");
        Assert.Equal([4, 2, 3], Numbers(stream));
    }

    [Fact]
    public async Task A_page_never_gets_a_position_behind_an_event_that_is_held()
    {
        object[] scopes = [.. Scopes, new { name = "topic", key = "clear" }];
        await using var stream = await _world.OpenAsync(_contact, scopes);
        await stream.UntilAsync("ready");
        _world.Rules.Unclear = $"topic/{_key}";
        // Only this check can hold the topic, because the answers about the other one go on.
        await WaitAsync(35);
        await _world.System().Live.SendAsync("topic", _key, new Comment("held", 1), Token);
        await _world.System().Live.SendAsync("topic", "clear", new Comment("free", 2), Token);
        await stream.UntilAsync("message");
        Assert.Equal([2], Numbers(stream));
        Assert.Null(stream.Events[^1].Id);

        // The connection breaks now. With the position of the second event the page would never get the first one.
        await using var again = await _world.OpenAsync(_contact, scopes, after: stream.Position);
        await again.UntilAsync("message");
        Assert.Equal([2], Numbers(again));
        _world.Rules.Unclear = null;
        await again.UntilAsync(() => Numbers(again).Contains(1), "the held event");
        await stream.UntilAsync(() => Numbers(stream).Contains(1), "the held event");
        await _world.System().Live.SendAsync("topic", "clear", new Comment("free", 3), Token);
        await again.UntilAsync(() => Numbers(again).Contains(3), "the next event");
        Assert.NotNull(again.Events[^1].Id);
    }

    [Fact]
    public async Task A_page_that_comes_back_while_an_event_is_held_gets_it_later()
    {
        await using var stream = await _world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        _world.Rules.IsDown = true;
        await WaitAsync(35);
        await _world.System().Live.SendAsync("topic", _key, new Comment("held", 1), Token);
        await Eventually.TrueAsync(async () => (long)(await _world.ScalarAsync("SELECT count(*) FROM portaqor.event"))! == 1);

        await using var again = await _world.OpenAsync(_contact, Scopes, after: stream.Position);
        await again.UntilAsync("ready", TimeSpan.FromSeconds(5));
        var position = again.Position;
        await WaitAsync(15);
        Assert.Single(again.Events);
        // Asking once cannot say "later", so it says that the service cannot answer.
        Assert.Equal(503, (await _world.AskAsync(_contact, Scopes, after: position)).Status);

        _world.Rules.IsDown = false;
        await again.UntilAsync("message");
        Assert.Equal([1], Numbers(again));
    }

    [Fact]
    public async Task A_stream_ends_after_200_seconds_and_never_later_than_its_token()
    {
        var time = new FastTime(50);
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:01:00" }, time, oneSite: true);
        var portal = world.First.Site.Portal;
        using var client = world.Client(null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", portal.Create(new PortalContact(_contact)).With(token => token.Claims["exp"] = time.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds()).Sign());
        var opened = time.GetTimestamp();
        await using var shortToken = await world.OpenAsync(_contact, Scopes, client: client);
        await using var longToken = await world.OpenAsync(_contact, Scopes);
        await shortToken.UntilAsync("ready");
        await longToken.UntilAsync("ready");

        await shortToken.UntilAsync(() => shortToken.HasEnded, "end with the token");
        Assert.InRange(time.GetElapsedTime(opened).TotalSeconds, 55, 90);
        Assert.False(longToken.HasEnded);
        await longToken.UntilAsync(() => longToken.HasEnded, "end after 200 seconds");
        Assert.InRange(time.GetElapsedTime(opened).TotalSeconds, 199, 230);

        foreach (var stream in new[] { shortToken, longToken }) Assert.Equal("""end {"reason":"time"}""", stream.Events[^1].ToString());
        Assert.True(longToken.Signs > shortToken.Signs, $"{longToken.Signs} signs of life");
    }

    private static IEnumerable<int> Numbers(PageStream stream) => stream.Events.Where(received => received.Event == "message")
        .Select(received => System.Text.Json.JsonElement.Parse(received.Data).GetProperty("data").GetProperty("number").GetInt32());

    /// <summary>Seconds of the fast clock.</summary>
    private static Task WaitAsync(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds / Factor), Token);
}
