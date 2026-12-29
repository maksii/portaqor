using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Echo;

public sealed class PresenceTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static object Form(string key) => new { name = "form", key };

    [Fact]
    public async Task Ten_contacts_with_two_tabs_each_and_a_refused_eleventh_contact_count_as_ten()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        var contacts = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var refused = Guid.NewGuid();
        world.Rules.Roles[contacts[0]] = ["Manager", "Reviewer"];
        world.Rules.Roles[contacts[1]] = ["Manager"];
        world.Rules.Roles[refused] = ["Manager"];
        world.Rules.Refuse(refused, "form/case-a");
        var streams = new List<PageStream>();
        try
        {
            foreach (var contact in contacts.Append(refused))
            {
                streams.Add(await world.OpenAsync(contact, [Form("case-a")]));
                streams.Add(await world.OpenAsync(contact, [Form("case-a")], on: second));
            }

            foreach (var stream in streams) await stream.UntilAsync("ready");
            var live = world.Call(contacts[0], second).Live;
            var presence = live.Presence;
            var count = await presence.CountAsync("form", "case-a", Token);
            Assert.Equal(10, count);
            Assert.Equal(new ActiveScope("case-a", 10), Assert.Single((await presence.ActiveAsync("form", new(), Token)).Items));
            Assert.Equal(contacts.Order(), (await presence.ViewersAsync("form", "case-a", new(), Token)).Items.Order());

            // The same person has a third tab open on another case. Only the private reminder follows them there.
            await using var other = await world.OpenAsync(contacts[0], [Form("case-b")]);
            await other.UntilAsync("ready");
            await live.SendAsync("form", "case-a", new FormEdit(count), Token);
            var managers = new LiveAudience(roles: ["Manager", "Reviewer"], contacts: [contacts[0], refused]);
            await live.SendAsync("form", "case-a", managers, new ReviewDue("Friday"), Token);
            await live.SendAsync(new LiveAudience(contacts: [contacts[0]]), new Greeting("pending"), Token);
            await world.System().Live.BroadcastAsync(new Maintenance(3), Token);

            const string Edit = """message {"type":"form.edited","scope":"form","key":"case-a","data":{"viewers": 10}}""";
            const string Deadline = """message {"type":"review.due","scope":"form","key":"case-a","data":{"day": "Friday"}}""";
            const string Pending = """message {"type":"greeting","data":{"text": "pending"}}""";
            const string End = """message {"type":"maintenance","data":{"minutes": 3}}""";
            await other.ShowsAsync(Pending, End);
            for (var index = 0; index < streams.Count; index++)
            {
                string[] expected = (index / 2) switch
                {
                    0 => [Edit, Deadline, Pending, End],
                    1 => [Edit, Deadline, End],
                    10 => [End],
                    _ => [Edit, End],
                };
                await streams[index].ShowsAsync(expected);
            }
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync();
        }

        await Eventually.PassesAsync(async () => Assert.Equal(0, await world.System().Live.Presence.CountAsync("form", "case-a", Token)));
    }

    [Fact]
    public async Task Only_authorized_open_forms_count_once_per_contact_across_instances_and_tabs()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var presence = world.Call(ada).Live.Presence;
        var scope = Form("a");
        await using var here = await world.OpenAsync(ada, [scope, scope, Form("b")]);
        await using var otherSite = await world.OpenAsync(Guid.NewGuid(), [scope], site: "partners");
        await using var otherEnvironment = await world.OpenAsync(Guid.NewGuid(), [scope], site: "shop");
        await using var there = await world.OpenAsync(ben, [scope], on: second);
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");
        await using (var tab = await world.OpenAsync(ada, [scope], on: second))
        {
            await tab.UntilAsync("ready");
            await Eventually.PassesAsync(async () => Assert.Equal(5L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence WHERE scope_key = 'a'")));
            Assert.Equal(2, await presence.CountAsync("form", "a", Token));
            var first = await presence.ViewersAsync("form", "a", new(Size: 1), Token);
            Assert.NotNull(first.NextToken);
            var next = await world.Call(ada, second).Live.Presence.ViewersAsync("form", "a", new(first.NextToken, 1), Token);
            Assert.Null(next.NextToken);
            Assert.Equal(new[] { ada, ben }.Order(), first.Items.Concat(next.Items).Order());
            var invalid = await Assert.ThrowsAsync<PortaqorException>(() => presence.ViewersAsync("form", "b", new(first.NextToken, 1), Token));
            Assert.Equal(ErrorCode.Invalid, invalid.Code);
        }

        await Eventually.PassesAsync(async () => Assert.Equal(4L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence WHERE scope_key = 'a'")));
        Assert.Equal(2, await presence.CountAsync("form", "a", Token));
        Assert.Equal(1, await world.System("partners").Live.Presence.CountAsync("form", "a", Token));
        Assert.Equal(1, await world.System("shop").Live.Presence.CountAsync("form", "a", Token));
    }

    [Fact]
    public async Task Discovery_checks_every_key_and_never_uses_a_refused_key_as_plaintext_continuation()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var contact = Guid.NewGuid();
        var presence = world.Call(contact).Live.Presence;
        await using var stream = await world.OpenAsync(Guid.NewGuid(), [Form("hidden"), Form("shown")]);
        await stream.UntilAsync("ready");
        await Eventually.PassesAsync(async () => Assert.Equal(1, await presence.CountAsync("form", "shown", Token)));
        world.Rules.Refuse(contact, "form/hidden");
        var first = await presence.ActiveAsync("form", new(Size: 1), Token);
        Assert.Empty(first.Items);
        Assert.NotNull(first.NextToken);
        Assert.DoesNotContain("hidden", first.NextToken, StringComparison.Ordinal);
        var next = await presence.ActiveAsync("form", new(first.NextToken, 1), Token);
        Assert.Null(next.NextToken);
        Assert.Equal(new ActiveScope("shown", 1), Assert.Single(next.Items));
        var invalid = await Assert.ThrowsAsync<PortaqorException>(() => world.Call(Guid.NewGuid()).Live.Presence.ActiveAsync("form", new(first.NextToken, 1), Token));
        Assert.Equal(ErrorCode.Invalid, invalid.Code);
        var denied = await Assert.ThrowsAsync<PortaqorException>(() => presence.ViewersAsync("form", "hidden", new(), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
        world.Rules.Unclear = "form/shown";
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => presence.ActiveAsync("form", new(), Token))).Code);
        Assert.Equal(ErrorCode.Invalid, (await Assert.ThrowsAsync<PortaqorException>(() => presence.ActiveAsync("form", new(Size: 0), Token))).Code);
    }

    [Fact]
    public async Task Contact_ids_require_separate_opt_in_and_expired_or_refused_streams_do_not_count()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var viewer = Guid.NewGuid();
        var presence = world.Call(Guid.NewGuid()).Live.Presence;
        world.Rules.Refuse(viewer, "form/blocked");
        await using var stream = await world.OpenAsync(viewer, [Form("blocked"), new { name = "page", key = "start" }, new { name = "topic", key = "off" }]);
        await stream.UntilAsync("ready");
        await world.AskAsync(viewer, [Form("poll")]);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await presence.CountAsync("page", "start", Token)));
        await world.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            VALUES ('main', 'customers', 'form', 'abandoned', gen_random_uuid(), gen_random_uuid(), now() - interval '1 second')
            """);
        Assert.Empty((await presence.ActiveAsync("form", new(), Token)).Items);
        Assert.Equal(0, await presence.CountAsync("form", "abandoned", Token));
        Assert.Empty((await presence.ViewersAsync("form", "abandoned", new(), Token)).Items);
        await Assert.ThrowsAsync<InvalidOperationException>(() => presence.ActiveAsync("topic", new(), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => presence.ViewersAsync("page", "start", new(), Token));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence WHERE scope = 'topic'"));
        var visitor = EchoWorld.Call(world.First, new Originator(OriginatorKind.Visitor), "customers").Live.Presence;
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => visitor.CountAsync("page", "start", Token))).Code);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => visitor.ActiveAsync("form", new(), Token))).Code);
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => visitor.ViewersAsync("form", "a", new(), Token))).Code);
    }

    [Fact]
    public async Task Only_explicit_allowed_polling_follows_renew_short_leases_and_overlap_streams_once()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var viewer = Guid.NewGuid();
        var presence = world.System().Live.Presence;
        world.Rules.Refuse(viewer, "form/hidden");
        Assert.Equal(200, (await world.AskAsync(viewer, [Form("a"), Form("hidden")], polling: true)).Status);
        Assert.Equal(1, await presence.CountAsync("form", "a", Token));
        Assert.Equal(0, await presence.CountAsync("form", "hidden", Token));
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at <= now() + interval '15 seconds' FROM portaqor.live_presence")));
        await using (var stream = await world.OpenAsync(viewer, [Form("a")]))
        {
            await stream.UntilAsync("ready");
            Assert.Equal(1, await presence.CountAsync("form", "a", Token));
            await world.AskAsync(viewer, [Form("a")], polling: true);
        }

        Assert.Equal(1, await presence.CountAsync("form", "a", Token));
        var earlier = world.Time.GetTimestamp();
        world.Rules.Refuse(viewer, "form/a");
        await world.AskAsync(viewer, [Form("a")], polling: true);
        await Eventually.PassesAsync(async () => Assert.Equal(0, await presence.CountAsync("form", "a", Token)));

        // Another tab's older, slower answer must not restore a lease that was just withdrawn.
        var streams = world.First.Services.GetRequiredService<LiveStreams>();
        var scope = world.First.Services.GetRequiredService<Registrations>().Scopes["form"];
        var granted = new Dictionary<Question, TopicAnswer>
        {
            [Question.AboutContact] = new(ScopeAnswer.Allowed, "contact"),
            [Question.AboutScope(scope, "a")] = new(ScopeAnswer.Allowed, "scope"),
        };
        var ignored = streams.PollPresence(world.Call(viewer), granted, earlier, null);
        Assert.NotNull(ignored);
        Assert.True(ignored.IsCompletedSuccessfully);
        await LiveStreams.WaitForPublicationAsync(ignored, Token);
        Assert.Equal(0, await presence.CountAsync("form", "a", Token));
    }

    [Fact]
    public async Task A_page_is_told_that_it_counts_and_a_hidden_one_that_polls_counts_until_its_slower_timer_asks_again()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var viewer = Guid.NewGuid();
        var presence = world.System().Live.Presence;
        world.Rules.Refuse(viewer, "form/refused");
        object topic = new { name = "topic", key = "a" };
        foreach (var (scopes, expected) in new[] { (new[] { topic, Form("a") }, true), ([topic], false), ([topic, Form("refused")], false) })
        {
            await using var stream = await world.OpenAsync(viewer, scopes);
            await stream.UntilAsync("ready");
            Assert.Equal(expected, IsPresent(JsonElement.Parse(stream.Events.First(received => received.Event == "ready").Data)));
            Assert.Equal(expected, IsPresent((await world.AskAsync(viewer, scopes)).Body));
        }

        await Eventually.PassesAsync(async () => Assert.Equal(0, await presence.CountAsync("form", "a", Token)));
        var reply = await world.AskAsync(viewer, [Form("a")], isHidden: true);
        Assert.False(reply.Body.TryGetProperty("shortLease", out _));
        Assert.Equal(1, await presence.CountAsync("form", "a", Token));
        const string Between = "SELECT expires_at BETWEEN now() + interval '65 seconds' AND now() + interval '90 seconds' FROM portaqor.live_presence";
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync(Between)));

        // A visible tab of the same contact does not shorten it.
        await world.AskAsync(viewer, [Form("a")], polling: true);
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync(Between)));

        static bool IsPresent(JsonElement data) => data.TryGetProperty("present", out var present) && present.GetBoolean();
    }

    [Fact]
    public async Task Poll_leases_are_bounded_by_token_and_contact_and_removed_on_deactivation_and_shutdown()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:TopicsPerContact"] = "1" });
        var second = await world.AddInstanceAsync();
        world.First.Site.Portal.TokenLifetime = TimeSpan.FromSeconds(10);
        var viewer = Guid.NewGuid();
        var presence = world.System().Live.Presence;
        Assert.Equal(200, (await world.AskAsync(viewer, [Form("a")], polling: true)).Status);
        Assert.Equal(200, (await world.AskAsync(viewer, [Form("b")], polling: true)).Status);
        Assert.Equal(new ActiveScope("a", 1), Assert.Single((await presence.ActiveAsync("form", new(), Token)).Items));
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT expires_at <= now() + interval '10 seconds' FROM portaqor.live_presence")));

        world.Rules.Refuse(viewer);
        Assert.Equal(403, (await world.AskAsync(viewer, [Form("b")], polling: true)).Status);
        Assert.Equal(0, await presence.CountAsync("form", "a", Token));

        var another = Guid.NewGuid();
        await world.AskAsync(another, [Form("a")], polling: true, on: second);
        Assert.Equal(1, await presence.CountAsync("form", "a", Token));
        await second.StopAsync();
        Assert.Equal(0, await presence.CountAsync("form", "a", Token));
    }

    [Fact]
    public async Task Held_or_revoked_permissions_remove_presence_and_a_fresh_grant_restores_it()
    {
        await using var world = await EchoWorld.StartAsync(postgres, time: new FastTime(10));
        var viewer = Guid.NewGuid();
        var presence = world.System().Live.Presence;
        await using var stream = await world.OpenAsync(viewer, [Form("a")]);
        await stream.UntilAsync("ready");
        await WaitForAsync(1);
        world.Rules.HoldContact = true;
        await WaitForAsync(0);
        world.Rules.HoldContact = false;
        await WaitForAsync(1);
        world.Rules.Refuse(viewer, "form/a");
        await stream.UntilAsync(() => stream.HasEnded, "revocation");
        await WaitForAsync(0);

        Task WaitForAsync(int count) => Eventually.PassesAsync(async () => Assert.Equal(count, await presence.CountAsync("form", "a", Token)));
    }
}
