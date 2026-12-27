using System.Buffers.Text;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Each test has its own queue. Tabs and devices share only the PostgreSQL database and portal identity.</summary>
public sealed class OneActiveTabTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid _reader = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();

    private sealed record Reminder(string Text);
    private sealed record Review(string Text);
    private sealed record Announcement(string Text);

    private Task<EchoWorld> StartAsync(TimeProvider? time = null) => EchoWorld.StartAsync(postgres, time: time, register: p =>
    {
        p.Message<Reminder>("reminder", LiveDelivery.OneActiveTab);
        p.Message<Review>("review", LiveDelivery.OneActiveTab, "topic", "case", "shared");
        p.Broadcast<Announcement>("announcement", LiveDelivery.OneActiveTab);
    });

    private static object Reminders => new { subscriptions = new[] { new { type = "reminder" } } };

    [Fact]
    public async Task A_job_and_form_view_without_notification_subscriptions_receives_only_ordinary_updates()
    {
        await using var world = await StartAsync();
        var job = Guid.CreateVersion7();
        world.Rules.AddJob(job, "customers", _reader);
        object[] scopes = [new { name = "topic", key = "page" }];
        await using var stream = await world.OpenAsync(_reader, scopes, [job]);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.System().Live;
        await live.SendToContactAsync(_reader, new Reminder("private"), Token);
        await live.SendAsync("topic", "page", new Review("page"), Token);
        await live.BroadcastAsync(new Announcement("site"), Token);
        await live.ChangedAsync("topic", "page", Token);
        await live.SendToContactAsync(_reader, new Greeting("ordinary"), Token);

        const string Changed = """changed {"scope":"topic","key":"page"}""";
        const string Ordinary = """message {"type":"greeting","data":{"text": "ordinary"}}""";
        await stream.ShowsAsync(Changed, Ordinary);
        await using var replay = await world.OpenAsync(_reader, scopes, [job], before);
        await replay.ShowsAsync(Changed, Ordinary);
        var (_, poll) = await world.AskAsync(_reader, scopes, [job], before);
        Assert.Equal(["changed", "message"], poll.GetProperty("events").EnumerateArray().Select(item => item.GetProperty("event").GetString()));
    }

    [Fact]
    public async Task Unrequested_hints_never_consume_the_replay_budget_for_ordinary_messages()
    {
        await using var world = await StartAsync();
        var before = (await world.AskAsync(_reader)).Body.GetProperty("position").GetString();
        await world.ExecuteAsync($$"""
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id)
            SELECT 'main', 'customers', 'main/customers/contact/{{_reader}}', 'notice', 'notice', '{{_reader}}'
              FROM generate_series(1, {{EventStore.Most + 1}})
            """);
        await world.System().Live.SendToContactAsync(_reader, new Greeting("ordinary"), Token);
        await Eventually.PassesAsync(async () =>
        {
            var (_, poll) = await world.AskAsync(_reader, after: before);
            Assert.Null(poll.GetProperty("reset").GetString());
            Assert.Equal("greeting", Assert.Single(poll.GetProperty("events").EnumerateArray()).GetProperty("data").GetProperty("type").GetString());
        });
        await using var replay = await world.OpenAsync(_reader, after: before);
        await replay.ShowsAsync("""message {"type":"greeting","data":{"text": "ordinary"}}""");
        Assert.Equal("position", (await world.AskAsync(_reader, after: before, notices: true)).Body.GetProperty("reset").GetString());
    }

    [Fact]
    public async Task Both_tabs_see_only_a_hint_but_exactly_one_can_claim_across_hosts()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        await using var first = await world.OpenAsync(_reader, notices: true);
        await using var tab = await world.OpenAsync(_reader, on: second, notices: true);
        await first.UntilAsync("ready");
        await tab.UntilAsync("ready");
        var before = first.Position;
        await world.System().Live.SendToContactAsync(_reader, new Reminder("private"), Token);
        await world.System().Live.SendToContactAsync(_reader, new Greeting("ordinary"), Token);

        await using var replay = await world.OpenAsync(_reader, after: before, on: second, notices: true);
        foreach (var page in new[] { first, tab, replay })
            await page.ShowsAsync("notice {}", """message {"type":"greeting","data":{"text": "ordinary"}}""");
        var (_, poll) = await world.AskAsync(_reader, after: before, notices: true);
        Assert.Collection(poll.GetProperty("events").EnumerateArray(),
            hint =>
            {
                Assert.Equal("notice", hint.GetProperty("event").GetString());
                Assert.Equal("{}", hint.GetProperty("data").GetRawText());
            },
            ordinary => Assert.Equal("greeting", ordinary.GetProperty("data").GetProperty("type").GetString()));
        Assert.DoesNotContain("private", poll.GetRawText(), StringComparison.Ordinal);

        var both = new { subscriptions = new[] { new { type = "reminder" }, new { type = "greeting" } } };
        var tabs = await Task.WhenAll(PostAsync(world, _reader, both), PostAsync(world, _reader, both, second));
        var won = Assert.Single(tabs.SelectMany(batch => batch));
        Assert.Equal("reminder", won.Type);
        Assert.Equal("private", won.Data.Text);
        Assert.Null(won.Scope);
        Assert.Null(won.Key);
        Assert.Empty(await PostAsync(world, _reader, both));
        Assert.Empty(await PostAsync(world, _other, both));
        Assert.Empty(await PostAsync(world, _reader, new { acknowledge = new[] { won.Lease }, both.subscriptions }, second));
        Assert.Empty(await PostAsync(world, _reader, both));
    }

    [Fact]
    public async Task Even_empty_hints_respect_the_audience_and_scope_on_live_delivery_replay_and_polling()
    {
        await using var world = await StartAsync();
        var excluded = Guid.CreateVersion7();
        var denied = Guid.CreateVersion7();
        world.Rules.Roles[_reader] = ["Desk"];
        world.Rules.Roles[_other] = ["Desk"];
        world.Rules.Refuse(denied, "topic/page");
        object[] scopes = [new { name = "topic", key = "page" }];
        await using var byRole = await world.OpenAsync(_reader, scopes, notices: true);
        await using var overlap = await world.OpenAsync(_other, scopes, notices: true);
        await using var outside = await world.OpenAsync(excluded, scopes, notices: true);
        await using var refused = await world.OpenAsync(denied, scopes, notices: true);
        var job = Guid.CreateVersion7();
        var key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        world.Rules.AddJob(job, "customers", RequestKeys.HashOfVisitor(key));
        using var visitor = world.Client(null);
        await using var publicJob = await PageStream.OpenAsync(visitor, "customers", new { jobs = new[] { job }, notices = true }, key);
        foreach (var stream in new[] { byRole, overlap, outside, refused, publicJob }) await stream.UntilAsync("ready");
        var before = byRole.Position;
        var audience = new LiveAudience(roles: ["Desk"], contacts: [_other, denied]);
        var live = world.System().Live;
        await live.SendAsync("topic", "page", audience, new Review("restricted"), Token);
        await live.BroadcastAsync(new Announcement("signed in"), Token);
        await live.BroadcastAsync(new Maintenance(3), Token);

        const string Hint = "notice {}";
        const string End = """message {"type":"maintenance","data":{"minutes": 3}}""";
        await byRole.ShowsAsync(Hint, Hint, End);
        await overlap.ShowsAsync(Hint, Hint, End);
        await outside.ShowsAsync(Hint, End);
        await refused.ShowsAsync(Hint, End);
        await publicJob.ShowsAsync(End);
        var (_, visitorPoll) = await world.AskAsync(null, jobs: [job], after: before, jobKey: key, notices: true);
        Assert.Equal("message", Assert.Single(visitorPoll.GetProperty("events").EnumerateArray()).GetProperty("event").GetString());

        world.Rules.Roles[_reader] = [];
        world.Rules.Roles[_other] = [];
        await using var revoked = await world.OpenAsync(_reader, scopes, after: before, notices: true);
        await using var named = await world.OpenAsync(_other, scopes, after: before, notices: true);
        await revoked.ShowsAsync(Hint, End);
        await named.ShowsAsync(Hint, Hint, End);
        Assert.Equal(["notice", "message"], await EventsAsync(_reader));
        Assert.Equal(["notice", "notice", "message"], await EventsAsync(_other));
        Assert.Equal(["notice", "message"], await EventsAsync(denied));

        async Task<string?[]> EventsAsync(Guid contact) =>
            [.. (await world.AskAsync(contact, scopes, after: before, notices: true)).Body.GetProperty("events").EnumerateArray()
                .Select(item => item.GetProperty("event").GetString())];
    }

    [Fact]
    public async Task Offline_contacts_claim_once_per_site_by_current_role_or_explicit_id()
    {
        await using var world = await StartAsync();
        var named = Guid.CreateVersion7();
        var wrongCase = Guid.CreateVersion7();
        world.Rules.Roles[_reader] = ["A", "B"];
        world.Rules.Roles[_other] = ["B"];
        world.Rules.Roles[wrongCase] = ["b"];
        var audience = new LiveAudience(roles: ["A", "B"], contacts: [_reader, named]);
        await world.System().Live.SendAsync(audience, new Reminder("deadline"), Token);
        world.Rules.Roles[_other] = [];

        // This instance and these clients did not exist when the handler sent the message.
        var second = await world.AddInstanceAsync();
        Assert.Empty(await PostAsync(world, _reader, Reminders, second, "partners"));
        Assert.Empty(await PostAsync(world, _reader, Reminders, second, "shop"));
        Assert.Empty(await PostAsync(world, _other, Reminders, second));
        Assert.Empty(await PostAsync(world, wrongCase, Reminders, second));
        world.Rules.Roles[_other] = ["B"];
        foreach (var contact in new[] { _reader, named, _other })
        {
            var won = Assert.Single(await PostAsync(world, contact, Reminders, second));
            Assert.Equal("deadline", won.Data.Text);
            await PostAsync(world, contact, new { acknowledge = new[] { won.Lease } });
            Assert.Empty(await PostAsync(world, contact, Reminders, second));
        }
    }

    [Fact]
    public async Task Only_the_signed_in_active_owner_on_this_site_can_renew_release_or_acknowledge()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        await world.System().Live.SendToContactAsync(_reader, new Reminder("private"), Token);
        var won = Assert.Single(await PostAsync(world, _reader, Reminders));
        var release = new { release = new[] { won.Lease } };
        var acknowledge = new { acknowledge = new[] { won.Lease } };
        var renew = new { renew = new[] { won.Lease } };
        await PostAsync(world, null, acknowledge, second, status: 401);
        await PostAsync(world, _other, acknowledge, second);
        await PostAsync(world, _reader, release, second, "partners");
        await PostAsync(world, _reader, acknowledge, second, "shop");
        world.Rules.Refuse(_reader);
        await PostAsync(world, _reader, acknowledge, second, status: 403);
        world.Rules.Allow(_reader);
        world.Rules.IsDown = true;
        await PostAsync(world, _reader, release, second, status: 503);
        world.Rules.IsDown = false;

        const string Expiry = "SELECT lease_until FROM portaqor.notification_receipt";
        await world.ExecuteAsync("UPDATE portaqor.notification_receipt SET lease_until = now() + interval '15 seconds'");
        var initial = Assert.IsType<DateTime>(await world.ScalarAsync(Expiry));
        await PostAsync(world, _other, renew, second);
        Assert.Equal(initial, await world.ScalarAsync(Expiry));
        await PostAsync(world, _reader, renew, second);
        Assert.True(Assert.IsType<DateTime>(await world.ScalarAsync(Expiry)) > initial);
        Assert.Empty(await PostAsync(world, _reader, Reminders));

        Assert.Empty(await PostAsync(world, _reader, release));
        var retry = Assert.Single(await PostAsync(world, _reader, Reminders, second));
        Assert.Equal(won.DeliveryId, retry.DeliveryId);
        Assert.NotEqual(won.Lease, retry.Lease);
        await PostAsync(world, _reader, release);
        Assert.Empty(await PostAsync(world, _reader, Reminders));
        await PostAsync(world, _reader, acknowledge);
        // The second tab disappears. Neither the old tab nor a late acknowledgement can settle an expired attempt.
        await world.ExecuteAsync("UPDATE portaqor.notification_receipt SET lease_until = now() - interval '1 second'");
        await PostAsync(world, _reader, new { acknowledge = new[] { retry.Lease } });
        var recovered = Assert.Single(await PostAsync(world, _reader, Reminders));
        Assert.Equal(won.DeliveryId, recovered.DeliveryId);
        Assert.NotEqual(retry.Lease, recovered.Lease);
        var done = new { acknowledge = new[] { recovered.Lease } };
        await PostAsync(world, _reader, done);
        await PostAsync(world, _reader, done, second);
        Assert.Empty(await PostAsync(world, _reader, Reminders, second));
        Assert.Equal(true, await world.ScalarAsync("SELECT acknowledged_at IS NOT NULL AND lease IS NULL FROM portaqor.notification_receipt"));
    }

    [Theory]
    [InlineData(true, 401)]
    [InlineData(false, 503)]
    public async Task A_sign_in_or_grant_that_expires_during_the_check_cannot_settle_or_claim(bool signInExpires, int status)
    {
        var clock = new PollClock();
        await using var world = await StartAsync(clock);
        var live = world.System().Live;
        await live.SendToContactAsync(_reader, new Reminder("first"), Token);
        var won = Assert.Single(await PostAsync(world, _reader, Reminders));
        await live.SendAsync("topic", "page", new Review("next"), Token);
        var subscriptions = new[] { new { type = "review", scope = "topic", key = "page" } };
        var acknowledge = new[] { won.Lease };
        if (signInExpires) world.First.Site.Portal.TokenLifetime = TimeSpan.FromSeconds(15);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Rules.Questions.Clear();
        world.Rules.Gate = answer.Task;
        var pending = PostAsync(world, _reader, new { subscriptions, acknowledge }, status: status);
        try
        {
            await Eventually.TrueAsync(() => !world.Rules.Questions.IsEmpty);
            clock.Advance(signInExpires ? 20 : 31);
        }
        finally
        {
            answer.TrySetResult();
        }

        await pending;
        Assert.Equal(won.Lease, await world.ScalarAsync("SELECT lease FROM portaqor.notification_receipt"));
        Assert.Equal("next", Assert.Single(await PostAsync(world, _reader, new { subscriptions, acknowledge })).Data.Text);
    }

    [Fact]
    public async Task A_slow_acknowledgement_cannot_start_a_new_lease_after_the_grant_expires()
    {
        var clock = new PollClock();
        await using var world = await StartAsync(clock);
        var live = world.System().Live;
        await live.SendToContactAsync(_reader, new Reminder("first"), Token);
        var first = Assert.Single(await PostAsync(world, _reader, Reminders));
        await live.SendToContactAsync(_reader, new Reminder("next"), Token);

        await using var connection = await world.First.Services.GetRequiredService<IDatabase>().Source.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using var hold = new NpgsqlCommand("SELECT lease FROM portaqor.notification_receipt FOR UPDATE", connection, transaction);
        Assert.Equal(first.Lease, await hold.ExecuteScalarAsync(Token));
        var request = new { acknowledge = new[] { first.Lease }, subscriptions = new[] { new { type = "reminder" } } };
        var pending = PostAsync(world, _reader, request, status: 503);
        await Eventually.TrueAsync(async () => await world.ScalarAsync("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid)))
            """, new NpgsqlParameter<int> { TypedValue = connection.ProcessID }) is true);
        clock.Advance(31);
        await transaction.CommitAsync(Token);
        await pending;

        Assert.Equal("next", Assert.Single(await PostAsync(world, _reader, Reminders)).Data.Text);
    }

    [Fact]
    public async Task Only_matching_subscriptions_claim_work_and_each_response_is_bounded()
    {
        await using var world = await StartAsync();
        for (var i = 0; i < 10; i++)
            await world.System().Live.SendToContactAsync(_reader, new Reminder($"item-{i}"), Token);
        var filter = new { type = "reminder" };
        var filters = Enumerable.Repeat(filter, 50).ToArray();
        await PostAsync(world, null, Reminders, status: 401);
        Assert.Empty(await PostAsync(world, _reader, new { }));
        Assert.Empty(await PostAsync(world, _reader, new { subscriptions = new[] { new { type = "reminder", scope = "topic", key = "page" } } }));
        await PostAsync(world, _reader, new { subscriptions = filters.Append(filter) }, status: 400);
        var batch = await PostAsync(world, _reader, new { subscriptions = filters });
        Assert.Equal(8, batch.Length);
        var release = new[] { batch[0].Lease };
        var acknowledge = batch.Select(item => item.Lease).ToArray();
        await PostAsync(world, _reader, new { release, acknowledge }, status: 400);
        await PostAsync(world, _reader, new { release, renew = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()) }, status: 400);
        await PostAsync(world, _reader, new { release, renew = new[] { Guid.Empty } }, status: 400);
        Assert.Equal(8L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt WHERE lease IS NOT NULL"));
        var rest = await PostAsync(world, _reader, new { acknowledge, subscriptions = new[] { filter } });
        Assert.Equal(2, rest.Length);
        Assert.Equal(10, batch.Concat(rest).Select(item => item.DeliveryId).Distinct().Count());
        await PostAsync(world, _reader, new { acknowledge = rest.Select(item => item.Lease) });
        Assert.Empty(await PostAsync(world, _reader, Reminders));
    }

    [Fact]
    public async Task Scope_and_audience_must_both_still_allow_the_exact_page_on_each_claim()
    {
        await using var world = await StartAsync();
        var live = world.Call(_other).Live;
        var audience = new LiveAudience(contacts: [_reader]);
        world.Rules.Refuse(_other, "topic/page");
        var denied = await Assert.ThrowsAsync<PortaqorException>(() => live.SendAsync("topic", "page", audience, new Review("blocked"), Token));
        Assert.Equal(ErrorCode.Denied, denied.Code);
        world.Rules.Allow(_other, "topic/page");
        await live.SendAsync("topic", "page", audience, new Review("named"), Token);
        await live.SendAsync("topic", "page", new LiveAudience(roles: ["Desk"]), new Review("staff"), Token);
        await live.SendAsync("topic", "next", new Review("public page"), Token);
        world.Rules.Roles[_reader] = ["Desk"];
        var here = new { type = "review", scope = "topic", key = "page" };
        var next = new { type = "review", scope = "topic", key = "next" };
        var page = new { subscriptions = new[] { here, here } };
        object[] invalid =
        [
            new { type = "review" }, new { type = "nonexistent" }, new { type = "review", scope = "topic", key = "other" },
            new { type = "review", scope = "case", key = "page" }, new { type = "review", scope = "form", key = "page" },
        ];
        Assert.Empty(await PostAsync(world, _reader, new { subscriptions = invalid }));
        Assert.Empty(await PostAsync(world, _other, page));
        world.Rules.Refuse(_reader, "topic/page");
        Assert.Empty(await PostAsync(world, _reader, page));
        world.Rules.Allow(_reader, "topic/page");
        world.Rules.Unclear = "topic/page";
        var allowed = Assert.Single(await PostAsync(world, _reader, new { subscriptions = new[] { here, next } }));
        Assert.Equal("public page", allowed.Data.Text);
        world.Rules.Unclear = null;

        var first = await PostAsync(world, _reader, page);
        Assert.Equal(["named", "staff"], first.Select(item => item.Data.Text).Order(StringComparer.Ordinal));
        Assert.All(first, item => Assert.Equal(("review", "topic", "page"), (item.Type, item.Scope, item.Key)));
        await PostAsync(world, _reader, new { release = first.Select(item => item.Lease) });
        world.Rules.Roles[_reader] = [];
        world.Rules.Refuse(_reader, "topic/page");
        Assert.Empty(await PostAsync(world, _reader, page));
        world.Rules.Allow(_reader, "topic/page");
        Assert.Equal("named", Assert.Single(await PostAsync(world, _reader, page)).Data.Text);
    }

    [Fact]
    public async Task Shared_scopes_keep_the_sender_filter_and_do_not_share_targeted_audiences_or_broadcasts()
    {
        await using var world = await StartAsync();
        var live = world.Call(_reader).Live;
        await live.SendAsync("shared", "room", new Review("everyone"), Token);
        await live.SendToOthersAsync("shared", "room", new Review("others"), Token);
        await live.SendToSelfAsync("shared", "room", new Review("self"), Token);
        await live.SendAsync("shared", "room", new LiveAudience(contacts: [_other]), new Review("named"), Token);
        await live.BroadcastAsync(new Announcement("site"), Token);
        object[] subscriptions = [new { type = "review", scope = "shared", key = "room" }, new { type = "announcement" }];
        Assert.Equal(["everyone", "self", "site"], await MessagesAsync(_reader, "customers"));
        Assert.Equal(["everyone", "named", "others", "site"], await MessagesAsync(_other, "customers"));
        Assert.Equal(["everyone", "others"], await MessagesAsync(_other, "partners"));
        Assert.Equal(["everyone", "self"], await MessagesAsync(_reader, "partners"));
        Assert.Empty(await MessagesAsync(_reader, "shop"));

        async Task<string[]> MessagesAsync(Guid contact, string site) =>
            [.. (await PostAsync(world, contact, new { subscriptions }, site: site)).Select(item => item.Data.Text).Order(StringComparer.Ordinal)];
    }

    private sealed record Delivery(Guid DeliveryId, Guid Lease, string Type, string? Scope, string? Key, Reminder Data);
    private sealed record Batch(int LeaseSeconds, Delivery[] Notifications);

    private static async Task<Delivery[]> PostAsync(EchoWorld world, Guid? contact, object body, Product? on = null, string site = "customers", int status = 200)
    {
        using var client = world.Client(contact, site, on);
        using var response = await client.PostAsJsonAsync($"/v1/{site}/notifications", body, Token);
        Assert.Equal(status, (int)response.StatusCode);
        if (!response.IsSuccessStatusCode) return [];
        var batch = await response.Content.ReadFromJsonAsync<Batch>(Token);
        Assert.NotNull(batch);
        Assert.Equal(30, batch.LeaseSeconds);
        Assert.InRange(batch.Notifications.Length, 0, 8);
        Assert.All(batch.Notifications, item =>
        {
            Assert.NotEqual(Guid.Empty, item.DeliveryId);
            Assert.NotEqual(Guid.Empty, item.Lease);
        });
        return batch.Notifications;
    }
}
