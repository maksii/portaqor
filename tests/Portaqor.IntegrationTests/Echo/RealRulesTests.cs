using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Live updates with every module as it is: the table permissions of a site, contacts in Dataverse and real jobs.</summary>
public sealed class RealRulesTests(PostgresFixture postgres)
{
    private const int Factor = 20;
    private readonly Guid _ada = Guid.CreateVersion7();
    private readonly Guid _ben = Guid.CreateVersion7();
    private readonly Guid _case = Guid.CreateVersion7();
    private readonly Guid _otherCase = Guid.CreateVersion7();
    private readonly FastTime _time = new(Factor);
    private Guid _role;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>What the job of the tests gets.</summary>
    public sealed record Order(string Text);

    [Fact]
    public async Task The_first_event_position_is_not_enough_while_an_environment_check_is_pending()
    {
        await using var product = await StartAsync(TimeProvider.System);
        var startup = product.Services.GetRequiredService<Hosting.StartupState>();
        startup.Complete(product.Services.GetRequiredService<Configuration.SiteRegistry>().Environments);
        var ready = EchoWorld.IsReadingAsync(product);
        await using var early = await OpenAsync(product, _ada, _case);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, early.Status);
        Assert.False(ready.IsCompleted);

        startup.Complete([]);
        await ready;
        await using var stream = await OpenAsync(product, _ada, _case);
        await stream.UntilAsync("ready");
        Assert.Equal("""{"refused":[]}""", stream.Events[0].Data);
    }

    [Fact]
    public async Task Only_the_contact_with_the_permission_follows_a_record()
    {
        await using var product = await StartAsync(TimeProvider.System);
        await using var ada = await OpenAsync(product, _ada, _case, _otherCase);
        await using var ben = await OpenAsync(product, _ben, _case);
        await ada.UntilAsync("ready");
        await ben.UntilAsync("ready");
        Assert.Equal("""{"refused":[1]}""", ada.Events[0].Data);
        Assert.Equal("""{"refused":[0]}""", ben.Events[0].Data);

        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        await system.Live.ChangedAsync("case", _otherCase, Token);
        await system.Live.ChangedAsync("case", _case, Token);
        await system.Live.SendAsync<Comment>("case", _case, new CommentWithSecret("new", "hidden"), Token);

        await ada.ShowsAsync(
            $$"""changed {"scope":"case","key":"{{_case}}"}""",
            $$$"""message {"type":"comment.added","scope":"case","key":"{{{_case}}}","data":{"text": "new", "number": 0}}""");
        Assert.Single(ben.Events);
        // Ben cannot send into the case of Ada either.
        var refusal = await Assert.ThrowsAsync<PortaqorException>(() =>
            EchoWorld.Call(product, new Originator(OriginatorKind.Contact, _ben), "customers").Live.SendAsync("case", _case, new Comment("x"), Token));
        Assert.Equal(ErrorCode.Denied, refusal.Code);
    }

    [Fact]
    public async Task A_notification_for_a_role_and_a_named_contact_still_requires_current_record_permission()
    {
        await using var product = await StartAsync(TimeProvider.System);
        var live = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live;
        var agents = new LiveAudience(roles: ["Agent"], contacts: [_ben]);
        await live.SendAsync("case", _case, agents, new Visit(_case), Token);
        await live.SendAsync("case", _otherCase, agents, new Visit(_otherCase), Token);
        var subscriptions = new[] { _case, _otherCase }.Select(id => new { type = "visit", scope = "case", key = $"{id}" });
        var ada = Assert.Single(await ExchangeAsync(product, _ada, new { subscriptions }));
        Assert.Equal(_case, ada.GetProperty("data").GetProperty("visitId").GetGuid());
        Assert.Empty(await ExchangeAsync(product, _ada, new { release = new[] { ada.GetProperty("lease").GetGuid() } }));

        // A fresh instance asks Dataverse again. Even a direct recipient cannot read the other contact's case.
        product.Site.Website.Unassign(_ada, _role);
        await using var second = await product.StartAnotherAsync();
        await EchoWorld.IsReadingAsync(second);
        Assert.Empty(await ExchangeAsync(second, _ada, new { subscriptions }));
        var ben = Assert.Single(await ExchangeAsync(second, _ben, new { subscriptions }));
        Assert.Equal(_otherCase, ben.GetProperty("data").GetProperty("visitId").GetGuid());
    }

    private static async Task<JsonElement[]> ExchangeAsync(Product instance, Guid contact, object body)
    {
        using var client = instance.Client(contact);
        using var response = await client.PostAsJsonAsync("/v1/customers/notifications", body, Token);
        response.EnsureSuccessStatusCode();
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("notifications").EnumerateArray()];
    }

    [Fact]
    public async Task A_role_notification_claim_uses_the_shortest_scope_age_even_if_another_subscription_allows_cached_roles()
    {
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Scope("normal").WithoutRecord("test").Allow(Rule.SignedIn());
            p.Scope("fresh").WithoutRecord("test").Allow(Rule.SignedIn()).MaxDecisionAge(TimeSpan.Zero);
            p.Message<Visit>("visit", LiveDelivery.OneActiveTab, "normal", "fresh");
        }, new ProductOptions { Prepare = site => Prepare(site, TimeProvider.System) });
        await Product.WaitForChangeListenerAsync(product);
        var live = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live;
        await live.SendAsync("fresh", "a", new LiveAudience(roles: ["Agent"]), new Visit(_case), Token);
        var subscriptions = new[] { new { type = "visit", scope = "normal", key = "a" }, new { type = "visit", scope = "fresh", key = "a" } };
        var first = Assert.Single(await ExchangeAsync(product, _ada, new { subscriptions }));
        Assert.Empty(await ExchangeAsync(product, _ada, new { release = new[] { first.GetProperty("lease").GetGuid() } }));
        product.Site.Website.Unassign(_ada, _role);
        Assert.Empty(await ExchangeAsync(product, _ada, new { subscriptions }));
        product.Site.Website.Assign(_ada, _role);
        Assert.Single(await ExchangeAsync(product, _ada, new { subscriptions }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_private_state_audience_uses_the_scope_age_even_when_the_handler_would_reuse_an_old_role(bool durable)
    {
        var rule = new DuringScopeCheck();
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Scope("fresh").WithoutRecord("test").Allow(Rule.Custom<DuringScopeCheck>()).MaxDecisionAge(TimeSpan.Zero);
            p.State<Presence>("note", "fresh", TimeSpan.FromMinutes(5), durable);
        }, new ProductOptions { Prepare = site => Prepare(site, TimeProvider.System), Services = services => services.AddSingleton(rule) });
        await Product.WaitForChangeListenerAsync(product);
        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        await system.State.SetAsync("note", "a", "one", new Presence("private"), new LiveAudience(roles: ["Agent"]), Token);
        var state = EchoWorld.Call(product, new Originator(OriginatorKind.Contact, _ada), "customers").State;
        Assert.Single(await state.GetAsync<Presence>("note", "a", Token));

        // The scope itself allows everyone. The role changes before the audience check.
        rule.OnCheck = () => product.Site.Website.Unassign(_ada, _role);
        Assert.Empty(await state.GetAsync<Presence>("note", "a", Token));
        product.Site.Website.Assign(_ada, _role);
        var denied = await Assert.ThrowsAsync<PortaqorException>(() =>
            state.UpdateAsync<Presence>("note", "a", "one", _ => throw new InvalidOperationException(), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
    }

    private sealed class DuringScopeCheck : IAccessEvaluator
    {
        public Action? OnCheck { get; set; }

        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
        {
            OnCheck?.Invoke();
            return Task.FromResult(AccessAnswer.Allow());
        }
    }

    [Fact]
    public async Task Audience_delivery_uses_current_web_roles_even_on_a_stream_without_scopes()
    {
        await using var product = await StartAsync(_time);
        await using var ada = await OpenAsync(product, _ada);
        await using var ben = await OpenAsync(product, _ben, _case);
        await ada.UntilAsync("ready");
        await ben.UntilAsync("ready");
        var live = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers").Live;
        var agents = new LiveAudience(roles: ["Agent"]);
        await live.SendAsync("case", _case, agents, new Comment("private"), Token);
        await live.SendAsync(agents, new Greeting("one"), Token);
        const string First = """message {"type":"greeting","data":{"text": "one"}}""";
        await ada.ShowsAsync(First);
        await ben.ShowsAsync(First);

        product.Site.Website.Unassign(_ada, _role);
        await Task.Delay(TimeSpan.FromSeconds(65.0 / Factor), Token);
        await live.SendAsync(agents, new Greeting("two"), Token);
        await live.SendAsync(new LiveAudience(contacts: [_ada]), new Greeting("direct"), Token);
        await ada.ShowsAsync(First, """message {"type":"greeting","data":{"text": "direct"}}""");
        await ben.ShowsAsync(First, """message {"type":"greeting","data":{"text": "two"}}""");
    }

    [Fact]
    public async Task Only_active_contacts_and_visitors_with_the_right_job_key_receive_site_notices()
    {
        await using var product = await StartAsync(TimeProvider.System);
        product.Dataverse.Update("contact", _ben, new { statecode = 1 });
        await using var allowed = await OpenAsync(product, _ada);
        await using var inactive = await OpenAsync(product, _ben);
        await using var missing = await OpenAsync(product, Guid.CreateVersion7());
        await allowed.UntilAsync("ready");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, inactive.Status);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, missing.Status);

        var key = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var job = await StartJobAsync(product, null, key, "public");
        await using var visitor = await PageStream.OpenAsync(product.Client(), "customers", new { jobs = new[] { job } }, key);
        await using var other = await PageStream.OpenAsync(product.Client(), "customers", new { jobs = new[] { job } }, key[..42] + (key[42] == 'A' ? 'E' : 'A'));
        await visitor.UntilAsync("ready");
        await other.UntilAsync("end");
        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        await system.Live.BroadcastAsync("members", new Order("internal"), Token);
        await system.Live.BroadcastAsync(new Maintenance(20), Token);
        await visitor.UntilAsync("message");
        await allowed.UntilAsync(() => allowed.Events.Count(e => e.Event == "message") == 2, "both broadcasts");
        Assert.Contains("internal", allowed.Raw, StringComparison.Ordinal);
        Assert.DoesNotContain("internal", visitor.Raw, StringComparison.Ordinal);
        Assert.Single(visitor.Events, item => item.Event == "message");
        foreach (var page in new[] { allowed, visitor })
            Assert.Equal("""message {"type":"maintenance","data":{"minutes": 20}}""", Assert.Single(page.Events, item => item.Event == "message" && item.Text("type") == "maintenance").ToString());
        Assert.DoesNotContain(other.Events, item => item.Event == "message");
        _continue.SetResult();
    }

    [Theory]
    [InlineData("role")]
    [InlineData("record")]
    [InlineData("contact")]
    public async Task Access_that_is_removed_in_Dataverse_ends_the_stream_within_sixty_seconds(string what)
    {
        await using var product = await StartAsync(_time);
        await using var stream = await OpenAsync(product, _ada, _case);
        await stream.UntilAsync("ready");
        // The facts about the contact are as old as they can be.
        await Task.Delay(TimeSpan.FromSeconds(10.0 / Factor), Token);
        Assert.False(stream.HasEnded);

        if (what == "role") product.Site.Website.Unassign(_ada, _role);
        else if (what == "record") product.Dataverse.Update("smp_case", _case, new { smp_contactid = _ben });
        else product.Dataverse.Update("contact", _ada, new { statecode = 1 });
        var lostAt = _time.GetTimestamp();
        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        var (seen, lastEvent) = (0, TimeSpan.Zero);
        while (!stream.HasEnded && _time.GetElapsedTime(lostAt) < TimeSpan.FromSeconds(100))
        {
            await system.Live.ChangedAsync("case", _case, Token);
            await Task.Delay(20, Token);
            if (stream.Events.Count(received => received.Event == "changed") is var count && count > seen) (seen, lastEvent) = (count, _time.GetElapsedTime(lostAt));
        }

        Assert.True(stream.HasEnded, "The stream is still open.");
        Assert.True(lastEvent < TimeSpan.FromSeconds(60), $"The last event came after {lastEvent}.");
        Assert.Equal("""end {"reason":"permission"}""", stream.Events[^1].ToString());
    }

    [Fact]
    public async Task While_Dataverse_is_away_events_wait_and_ten_tabs_ask_no_more_than_one()
    {
        await using var product = await StartAsync(_time);
        await Product.WaitForChangeListenerAsync(product);
        var tabs = new List<PageStream>();
        for (var tab = 0; tab < 10; tab++) tabs.Add(await OpenAsync(product, _ada, _case));
        foreach (var tab in tabs) await tab.UntilAsync("ready");
        product.Dataverse.Requests.Clear();
        var began = _time.GetTimestamp();
        await Task.Delay(TimeSpan.FromSeconds(100.0 / Factor), Token);
        // One question about the row for each check of the contact. A machine that stood still for a while asks late.
        await Eventually.TrueAsync(() => product.Dataverse.Requests.For("smp_case").Count >= 2, TimeSpan.FromSeconds(30), "the checks of the contact");
        Assert.InRange(product.Dataverse.Requests.For("smp_case").Count, 2, 1 + (int)(_time.GetElapsedTime(began) / Portaqor.Echo.LiveStreams.CheckEvery));

        product.Dataverse.Faults.Add(Fault.Unavailable(), _ => true);
        // The last permission counts for 30 seconds, and a check that has begun may ask Dataverse again for some time.
        await Task.Delay(TimeSpan.FromSeconds(60.0 / Factor), Token);
        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        for (var number = 1; number <= 3; number++) await system.Live.SendAsync("case", _case, new Comment("held", number), Token);
        await Task.Delay(TimeSpan.FromSeconds(20.0 / Factor), Token);
        Assert.All(tabs, tab => Assert.DoesNotContain(tab.Events, received => received.Event == "message"));
        Assert.All(tabs, tab => Assert.False(tab.HasEnded));

        product.Dataverse.Faults.Clear();
        foreach (var tab in tabs)
        {
            await tab.UntilAsync(() => tab.Events.Count(received => received.Event == "message") == 3, "the held events", TimeSpan.FromSeconds(30));
            Assert.Equal([1, 2, 3], tab.Events.Where(received => received.Event == "message").Select(received => JsonElement.Parse(received.Data).GetProperty("data").GetProperty("number").GetInt32()));
            await tab.DisposeAsync();
        }
    }

    [Fact]
    public async Task Pages_follow_a_running_job_to_its_end()
    {
        await using var product = await StartAsync(TimeProvider.System);
        var visitorKey = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var own = await StartJobAsync(product, _ada, null, "first");
        var ofVisitor = await StartJobAsync(product, null, visitorKey, "second");
        await using var ada = await PageStream.OpenAsync(product.Client(_ada), "customers", new { jobs = new[] { own, ofVisitor } });
        await using var ben = await PageStream.OpenAsync(product.Client(_ben), "customers", new { jobs = new[] { own } });
        await using var visitor = await PageStream.OpenAsync(product.Client(), "customers", new { jobs = new[] { ofVisitor } }, visitorKey);
        await using var stranger = await PageStream.OpenAsync(product.Client(), "customers", new { jobs = new[] { ofVisitor } }, visitorKey[..42] + (visitorKey[42] == 'A' ? 'E' : 'A'));
        foreach (var stream in new[] { ada, ben, visitor, stranger }) await stream.UntilAsync("ready");
        Assert.Equal(["""{"refused":[1]}""", """{"refused":[0]}""", """{"refused":[]}""", """{"refused":[0]}"""], new[] { ada, ben, visitor, stranger }.Select(stream => stream.Events[0].Data));

        _continue.SetResult();

        foreach (var (stream, id) in new[] { (ada, own), (visitor, ofVisitor) })
        {
            await stream.UntilAsync(() => stream.Events[^1].Event == "job" && stream.Events[^1].Text("state") == "succeeded", "the end of the job");
            var events = stream.Events.Where(received => received.Event == "job").ToList();
            Assert.All(events, received => Assert.Equal($"{id}", received.Text("id")));
            // The reports arrive in their order, and no event has the result.
            var versions = events.Select(received => int.Parse(received.Text("version"), System.Globalization.CultureInfo.InvariantCulture)).ToList();
            Assert.Equal(versions.Order(), versions);
            Assert.Contains(events, received => received.Data.Contains("\"percent\":80,\"step\":\"Almost done\"", StringComparison.Ordinal));
            Assert.DoesNotContain("result-of", stream.Raw, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(ben.Events, received => received.Event == "job");
        Assert.DoesNotContain(stranger.Events, received => received.Event == "job");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(23, false)]
    [InlineData(24, true)]
    public async Task Jobs_can_reduce_or_turn_off_progress_data_without_losing_status(int bytes, bool included)
    {
        _liveBytes = bytes;
        await using var product = await StartAsync(TimeProvider.System);
        var id = await StartJobAsync(product, _ada, null, "", "facts");
        await using var ada = await PageStream.OpenAsync(product.Client(_ada), "customers", new { jobs = new[] { id } });
        await ada.UntilAsync("ready");
        _next.Writer.TryWrite(true);
        await ada.UntilAsync(() => ada.Events.Any(received => IsAt(received, "small")), "first report");
        var small = JsonElement.Parse(ada.Events.First(received => IsAt(received, "small")).Data);
        Assert.Equal(included, small.TryGetProperty("data", out _));
        Assert.Equal(!included, small.TryGetProperty("dataOmitted", out _));
        Assert.Equal("Zoë", (await ReadJobAsync(product, id)).GetProperty("data").GetProperty("name").GetString());
        if (bytes == 0)
        {
            await using var connection = await product.Services.GetRequiredService<global::Portaqor.Storage.IDatabase>().OpenAsync(Token);
            await using var command = new Npgsql.NpgsqlCommand("SELECT count(*) FROM portaqor.event WHERE kind = 'job' AND payload::text LIKE '%Zoë%'", connection);
            Assert.Equal(0L, await command.ExecuteScalarAsync(Token));
        }

        for (var i = 0; i < 8; i++) _next.Writer.TryWrite(true);
        await ada.UntilAsync(() => ada.Events[^1].Text("state") == "succeeded", "completed");
        if (bytes == 0) Assert.DoesNotContain("\"data\"", ada.Raw, StringComparison.Ordinal);

        // One host now permits everything, or tightens what another host originally permitted.
        _liveBytes = included ? 0 : 1024;
        await using var changed = await product.StartAnotherAsync();
        await EchoWorld.IsReadingAsync(changed);
        using var client = changed.Client(_ada);
        using var poll = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/events")
        {
            Content = JsonContent.Create(new { jobs = new[] { id }, after = ada.Events[0].Id }),
        };
        poll.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(poll, Token);
        response.EnsureSuccessStatusCode();
        var events = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("events");
        var first = events.EnumerateArray().Select(e => e.GetProperty("data")).First(e => e.TryGetProperty("step", out var step) && step.GetString() == "small");
        Assert.True(first.GetProperty("dataOmitted").GetBoolean());
        Assert.False(first.TryGetProperty("data", out _));
    }

    private int _liveBytes = 1024;

    [Fact]
    public async Task Small_progress_data_comes_with_the_event_and_more_is_only_mentioned()
    {
        await using var product = await StartAsync(TimeProvider.System);
        var id = await StartJobAsync(product, _ada, null, "", "facts");
        await using var ada = await PageStream.OpenAsync(product.Client(_ada), "customers", new { jobs = new[] { id } });
        await using var ben = await PageStream.OpenAsync(product.Client(_ben), "customers", new { jobs = new[] { id } });
        foreach (var stream in new[] { ada, ben }) await stream.UntilAsync("ready");
        var position = ada.Events[0].Id;

        async Task<JsonElement> NextAsync(string step)
        {
            _next.Writer.TryWrite(true);
            await ada.UntilAsync(() => ada.Events.Any(received => IsAt(received, step)), step);
            return JsonElement.Parse(ada.Events.First(received => IsAt(received, step)).Data);
        }

        var small = await NextAsync("small");
        Assert.Equal("""{"name":"Zoë","rows":7}""", small.GetProperty("data").GetRawText());
        Assert.False(small.TryGetProperty("dataOmitted", out _));
        // PostgreSQL's extra spaces must not put a 1,024-byte array over the wire limit.
        var exact = (await NextAsync("exact")).GetProperty("data");
        Assert.Equal(1024, exact.GetRawText().Length);
        Assert.Equal(10, exact[510].GetInt32());
        var oneOver = await NextAsync("oneOver");
        Assert.True(oneOver.GetProperty("dataOmitted").GetBoolean());
        Assert.False(oneOver.TryGetProperty("data", out _));
        // Almost 4 KB, and one that is just too large for an event but not for the row of the event.
        foreach (var step in new[] { "large", "over" })
        {
            var large = await NextAsync(step);
            Assert.True(large.GetProperty("dataOmitted").GetBoolean());
            Assert.False(large.TryGetProperty("data", out _));
            Assert.Equal(step == "large" ? 4000 : 1100, (await ReadJobAsync(product, id)).GetProperty("data").GetProperty("name").GetString()!.Length);
        }

        Assert.Equal(1, (await NextAsync("again")).GetProperty("data").GetProperty("rows").GetInt32());
        var none = await NextAsync("none");
        Assert.False(none.TryGetProperty("data", out _));
        Assert.False(none.TryGetProperty("dataOmitted", out _));
        Assert.Equal(2, (await NextAsync("last")).GetProperty("data").GetProperty("rows").GetInt32());
        _next.Writer.TryWrite(true);
        await ada.UntilAsync(() => ada.Events[^1].Text("state") == "succeeded", "the end of the job");
        // The end has the last progress, as the state of the job.
        Assert.Equal(2, JsonElement.Parse(ada.Events[^1].Data).GetProperty("data").GetProperty("rows").GetInt32());
        Assert.False(ada.HasEnded);

        // A page that polls or comes back gets the same.
        using var client = product.Client(_ada);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/events") { Content = JsonContent.Create(new { jobs = new[] { id }, after = position }) };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, Token);
        var polled = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("events").EnumerateArray().Select(item => item.GetProperty("data").GetRawText());
        Assert.Equal(ada.Events.Where(received => received.Event == "job").Select(received => received.Data), polled);

        // Somebody who may not follow the job gets nothing of it, and nothing is in the logs.
        Assert.Equal("""ready {"refused":[0]}""", Assert.Single(ben.Events).ToString());
        Assert.DoesNotContain(product.Logs.Entries, entry => entry.Contains("Zoë", StringComparison.Ordinal));
    }

    private static bool IsAt(PageEventText received, string step) => received.Event == "job" && received.Data.Contains($"\"step\":\"{step}\"", StringComparison.Ordinal);

    private async Task<JsonElement> ReadJobAsync(Product product, Guid id)
    {
        using var client = product.Client(_ada);
        return await client.GetFromJsonAsync<JsonElement>($"/v1/customers/jobs/{id}", Token);
    }

    [Fact]
    public async Task The_browser_client_follows_a_job_to_its_result()
    {
        await using var product = await StartAsync(TimeProvider.System);
        var id = await StartJobAsync(product, _ada, null, "client");
        await using var page = LivePage.Start(product, _ada, product.Url, scopes: [], jobs: [id]);
        await page.UntilAsync("[\"ready\"]");
        await page.UntilAsync("[\"job\",\"running\",10,null]");
        _continue.SetResult();

        await page.UntilAsync("[\"job\",\"succeeded\",100,{\"text\":\"result-of client\"}]");
        Assert.DoesNotContain(page.Lines, line => line.StartsWith("[\"error", StringComparison.Ordinal) || line.StartsWith("[\"refused", StringComparison.Ordinal));
    }

    private readonly TaskCompletionSource _continue = new();
    private readonly System.Threading.Channels.Channel<bool> _next = System.Threading.Channels.Channel.CreateUnbounded<bool>();

    private async Task<Product> StartAsync(TimeProvider time)
    {
        var product = await Product.StartAsync(postgres, Register, new ProductOptions
        {
            Prepare = site => Prepare(site, time),
            Services = services => services.AddSingleton(time),
            Settings = new Dictionary<string, string?> { ["Portaqor:Live:SlowReader"] = "00:01:00", ["Portaqor:Live:StreamDuration"] = "00:30:00" },
        });
        await EchoWorld.IsReadingAsync(product);
        return product;
    }

    private void Register(PortaqorBuilder p)
    {
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        p.Message<Comment>("comment.added", "case");
        p.Message<Visit>("visit", LiveDelivery.OneActiveTab, "case");
        p.Message<Greeting>("greeting");
        p.Broadcast<Maintenance>("maintenance");
        p.Broadcast<Order>("members", includeVisitors: false);
        RegisterFacts(p);
        p.Job<Order, Order>("order").WithoutRecord("Invented for tests.").Allow(Rule.Custom<Everybody>()).StartableByPages().Public(new PublicLimits(10, 100, 1000, 1000), input => input.Text)
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.ReportAsync(new JobProgress(10, "Begins"), cancellationToken);
                await _continue.Task.WaitAsync(cancellationToken);
                await context.ReportAsync(new JobProgress(80, "Almost done"), cancellationToken);
                return new Order($"result-of {input.Text}");
            });
    }

    private void RegisterFacts(PortaqorBuilder p) =>
        p.Job<Order, Order>("facts").WithoutRecord("Invented for tests.").Allow(Rule.SignedIn()).StartableByPages().LiveProgressData(_liveBytes).Handle(async (context, input, cancellationToken) =>
        {
            (string Step, object? Data)[] reports =
            [
                ("small", new { name = "Zoë", rows = 7 }),
                ("exact", new int[510].Append(10).ToArray()), ("oneOver", new int[510].Append(100).ToArray()),
                ("large", new { name = new string('x', 4000) }), ("over", new { name = new string('x', 1100) }),
                ("again", new { rows = 1 }), ("none", null), ("last", new { rows = 2 }),
            ];
            foreach (var (step, value) in reports)
            {
                await _next.Reader.ReadAsync(cancellationToken);
                await context.ReportAsync(new JobProgress(50, step, value), cancellationToken);
            }

            await _next.Reader.ReadAsync(cancellationToken);
            return input;
        });

    private void Prepare(ProductSite site, TimeProvider time)
    {
        site.Portal.Time = time;
        site.Dataverse.Table("smp_Case", table => table.Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Title");
        foreach (var (contact, id) in new[] { (_ada, _case), (_ben, _otherCase) })
        {
            site.Dataverse.Add("contact", contact, new { fullname = "Invented Person" });
            site.Dataverse.Add("smp_case", id, new { smp_title = "Pump", smp_contactid = contact });
        }

        _role = site.Website.Role("Agent");
        site.Website.Permission("own cases", "smp_case", Scope.Contact, Rights.Read, [_role], "smp_contact_smp_case");
        site.Website.Assign(_ada, _role).Assign(_ben, _role);
    }

    private static Task<PageStream> OpenAsync(Product product, Guid contact, params Guid[] cases) =>
        PageStream.OpenAsync(product.Client(contact), "customers", new { scopes = cases.Select(id => new { name = "case", key = $"{id}" }) });

    private static async Task<Guid> StartJobAsync(Product product, Guid? contact, string? visitorKey, string text, string type = "order")
    {
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/jobs/{type}") { Content = JsonContent.Create(new { text }) };
        request.Headers.Add("Idempotency-Key", visitorKey ?? Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True((int)response.StatusCode == 202, body);
        return JsonElement.Parse(body).GetProperty("id").GetGuid();
    }

    private sealed class Everybody : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }
}
