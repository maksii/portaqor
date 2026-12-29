using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class MessageTests(PostgresFixture postgres)
{
    public sealed record Hint(string Text);

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid _sender = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly object[] _topics = [new { name = "topic", key = "a" }];

    private static void Register(PortaqorBuilder p)
    {
        p.Message<Hint>("short", "topic").KeptFor(TimeSpan.FromMinutes(1));
        p.Message<Hint>("long", "topic");
        p.Message<Hint>("plain");
        p.Broadcast<Hint>("everywhere");
        p.Message<Hint>("inbox", LiveDelivery.OneActiveTab, "shared").KeptFor(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Online_only_routes_cross_hosts_but_never_fill_a_poll_or_replay()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            Register(p);
            p.Message<Hint>("online", "topic").WithoutReplay().KeptFor(TimeSpan.FromMinutes(1));
            p.Message<Hint>("direct").WithoutReplay();
            p.Broadcast<Hint>("announce").WithoutReplay();
        });
        var second = await world.AddInstanceAsync();
        await using var stream = await world.OpenAsync(_other, _topics, on: second);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.Call(_sender).Live;
        var hint = new Hint("gone");
        await live.SendAsync("online", "topic", "a", hint, Token);
        await live.SendToOthersAsync("online", "topic", "a", hint, Token);
        await live.SendToSelfAsync("online", "topic", "a", hint, Token);
        await live.SendAsync("online", "topic", "a", new LiveAudience(contacts: [_other]), hint, Token);
        await live.SendToContactAsync("direct", _other, hint, Token);
        await live.BroadcastAsync("announce", hint, Token);
        await live.SendAsync("long", "topic", "a", new Hint("kept"), Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        Assert.Equal(["online", "online", "online", "direct", "announce", "long"], stream.Events.Where(e => e.Event == "message").Select(e => e.Text("type")));
        await VerifyReplayAsync(world, second, before);
        await world.First.Services.GetRequiredService<ContactData>().EraseAsync(
            global::Portaqor.Vestige.AuditEntry.ForCommand("main", null, "contact.erase"), _other, _ => { }, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'direct' OR payload ? 'contacts'"));
    }

    [Fact]
    public async Task Replay_honors_both_the_original_and_the_current_policy()
    {
        var original = true;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            Register(p);
            p.Message<Hint>("was", "topic");
            if (original) p.WithoutReplay();
            p.Message<Hint>("now", "topic");
            if (!original) p.WithoutReplay();
        });
        await using var stream = await world.OpenAsync(_other, _topics);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.Call(_sender).Live;
        foreach (var name in new[] { "was", "now" }) await live.SendAsync(name, "topic", "a", new Hint("gone"), Token);
        await live.SendAsync("long", "topic", "a", new Hint("kept"), Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        original = false;
        await VerifyReplayAsync(world, await world.AddInstanceAsync(), before);
    }

    [Fact]
    public async Task A_newer_contact_only_broadcast_never_goes_to_an_older_instances_visitor_topic()
    {
        var visitors = true;
        await using var world = await EchoWorld.StartAsync(postgres, register: p => p.Broadcast<Hint>("company", includeVisitors: visitors));
        var first = world.First.Services.GetRequiredService<EventStore>();
        var before = world.First.Services.GetRequiredService<LiveStreams>().State!.Position;
        await world.System().Live.BroadcastAsync("company", new Hint("earlier"), Token);
        visitors = false;
        var second = await world.AddInstanceAsync();
        var current = second.Services.GetRequiredService<EventStore>();
        var sender = world.Call(_sender, second);
        await sender.Live.BroadcastAsync("company", new Hint("later"), Token);
        await Eventually.TrueAsync(async () => (await current.ReadAsync(before, Token)).Events.Count(e => e.Subject == "company") == 2);
        var read = (await current.ReadAsync(before, Token)).Events;
        var last = read[^1].Position;
        var topic = Topics.Broadcast(sender.Site);
        Assert.All(read.Where(e => e.Subject == "company"), e => Assert.True(e.ContactsOnly));
        Assert.Empty((await current.ReadMissedAsync([topic], [], before, last, null, [], false, Token))!);
        var old = Assert.Single((await first.ReadMissedAsync([topic], [], before, last, null, [], false, Token))!);
        Assert.Contains("earlier", Encoding.UTF8.GetString(old.Payload!), StringComparison.Ordinal);
        Assert.Equal(2, (await current.ReadMissedAsync([topic, Topics.Audience(sender.Site)], [], before, last, _other, [], false, Token))!.Count);
    }

    [Fact]
    public async Task Named_recipients_exclude_later_role_members_from_current_and_older_deliveries()
    {
        var strict = false;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            foreach (var delivery in new[] { LiveDelivery.AllTabs, LiveDelivery.OneActiveTab })
            {
                p.Message<Hint>(delivery == LiveDelivery.AllTabs ? "current" : "queued", delivery, "topic");
                if (strict) p.NamedRecipientsOnly();
            }
        });
        var before = world.First.Services.GetRequiredService<LiveStreams>().State!.Position;
        var hint = new Hint("private");
        var live = world.Call(_sender).Live;
        await live.SendAsync("queued", "topic", "a", hint, Token);
        await live.SendAsync("current", "topic", "a", hint, Token);
        strict = true;
        var second = await world.AddInstanceAsync();
        var sender = world.Call(_sender, second);
        var audience = new LiveAudience(contacts: [_other]);
        foreach (var name in new[] { "current", "queued" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.Live.SendAsync(name, "topic", "a", hint, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.Live.SendToOthersAsync(name, "topic", "a", hint, Token));
            var roles = new LiveAudience(roles: ["Members"], contacts: [_other]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => sender.Live.SendAsync(name, "topic", "a", roles, hint, Token));
            await sender.Live.SendAsync(name, "topic", "a", audience, hint, Token);
        }

        var store = second.Services.GetRequiredService<NotificationStore>();
        Assert.Single(await store.ClaimAsync(sender.Site, _other, [], [new NoticeFilter("queued", "topic", "a")], Token));
        Assert.Empty(await store.ClaimAsync(sender.Site, Guid.NewGuid(), ["Members"], [new NoticeFilter("queued", "topic", "a")], Token));
        var events = second.Services.GetRequiredService<EventStore>();
        await Eventually.TrueAsync(async () => (await events.ReadAsync(before, Token)).Events.Any(item => item.Subject == "current"));
        var current = (await events.ReadAsync(before, Token)).Events;
        Assert.Single(current, e => e.Subject == "current");
        string[] topics = [Topics.Scope(sender.Site, false, "topic", "a"), Topics.Audience(sender.Site, "topic", "a")];
        var replay = await events.ReadMissedAsync(topics, [], before, current[^1].Position, _other, [], false, Token);
        Assert.NotNull(replay);
        Assert.Single(replay, e => e.Subject == "current");
    }

    [Fact]
    public async Task Names_select_the_contract_and_route_and_cannot_bypass_authorization()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        await using var stream = await world.OpenAsync(_other, _topics);
        await stream.UntilAsync("ready");
        var live = world.Call(_sender).Live;
        var hint = new Hint("alert");
        var audience = new LiveAudience(contacts: [_other]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("topic", "a", hint, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("unknown", "topic", "a", hint, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("short", "topic", "a", new Comment("alert"), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.BroadcastAsync("long", hint, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToContactAsync("long", _other, hint, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendAsync("everywhere", audience, hint, Token));
        world.Rules.Refuse(_sender, "topic/b");
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => live.SendAsync("short", "topic", "b", hint, Token))).Code);
        await live.SendAsync("long", "topic", "a", hint, Token);
        await live.SendToOthersAsync("short", "topic", "a", hint, Token);
        await live.SendToSelfAsync("short", "topic", "a", hint, Token);
        await live.SendAsync("long", "topic", "a", audience, hint, Token);
        await live.SendAsync("plain", audience, hint, Token);
        await live.SendToContactAsync("plain", _other, hint, Token);
        await live.BroadcastAsync("everywhere", hint, Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        Assert.Equal(["long", "short", "long", "plain", "plain", "everywhere"], stream.Events.Where(e => e.Event == "message").Select(e => e.Text("type")));
    }

    [Fact]
    public async Task Only_the_sender_on_the_original_site_can_withdraw_and_every_instance_stops_replay()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        await using var stream = await world.OpenAsync(_other, _topics, on: second);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.Call(_sender).Live;
        var id = await live.SendAsync("short", "topic", "a", new Hint("gone"), Token);
        var direct = await live.SendToContactAsync("plain", _other, new Hint("gone"), Token);
        await live.SendAsync("long", "topic", "a", new Hint("kept"), Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        Assert.Equal(3, stream.Events.Count(e => e.Event == "message"));
        foreach (var stranger in new[] { world.Call(_other), world.Call(_sender, site: "partners"), world.Call(_sender, site: "shop"), world.System() })
        {
            await stranger.Live.WithdrawAsync(id, Token);
            await stranger.Live.WithdrawAsync(direct, Token);
        }

        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE payload->>'text' = 'gone'"));
        foreach (var message in new[] { id, id, direct })
            await world.Call(_sender, second).Live.WithdrawAsync(message, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE payload->>'text' = 'gone'"));
        await VerifyReplayAsync(world, second, before);
    }

    [Fact]
    public async Task Visitors_cannot_withdraw_each_others_direct_sends()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var visitor = new Originator(OriginatorKind.Visitor);
        var id = await EchoWorld.Call(world.First, visitor, "customers").Live.SendToContactAsync("plain", _other, new Hint("protected"), Token);
        var live = EchoWorld.Call(world.First, visitor, "customers").Live;
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => live.WithdrawAsync(id, Token))).Code);
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'plain' AND message_sender IS NULL"));
    }

    [Fact]
    public async Task A_direct_message_is_erased_with_the_sender_without_exporting_its_recipient()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        await world.Call(_sender).Live.SendToContactAsync("plain", _other, new Hint("private-direct"), Token);
        await world.Call(_sender, site: "shop").Live.SendToContactAsync("plain", _other, new Hint("other-environment"), Token);
        var data = world.First.Services.GetRequiredService<ContactData>();
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        await data.ExportAsync("main", _sender, output, Token);
        Assert.Contains("private-direct", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_other.ToString(), output.ToString(), StringComparison.OrdinalIgnoreCase);
        await data.EraseAsync(global::Portaqor.Vestige.AuditEntry.ForCommand("main", null, "contact.erase"), _sender, _ => { }, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'plain' AND environment = 'main'"));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'plain' AND environment = 'other'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_withdrawn_after_it_was_queued_never_reaches_a_slow_page(bool replay)
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        var database = new CountOpens(second.Services.GetRequiredService<IDatabase>());
        using var store = new EventStore(database, second.Services.GetRequiredService<global::Portaqor.Definitions.Registrations>());
        var streams = second.Services.GetRequiredService<LiveStreams>();
        var before = streams.State!;
        var sender = world.Call(_sender);
        var reader = world.Call(_other, second);
        var id = await sender.Live.SendToContactAsync("plain", _other, new Hint("gone"), Token);
        var kept = await sender.Live.SendToContactAsync("plain", _other, new Hint("kept"), Token);
        await Eventually.TrueAsync(async () => (await store.ReadAsync(before.Position, Token)).Events.Count >= 2);

        var http = new DefaultHttpContext();
        await using var output = new MemoryStream();
        http.Response.Body = output;
        var stream = new LiveStream(streams, http, new Receiver(reader.Site, reader.Originator, null), [], null);
        var read = (await store.ReadAsync(before.Position, Token)).Events;
        var pending = replay
            ? await store.ReadMissedAsync([Topics.Contact(reader.Site, _other)], [], before.Position, read[^1].Position, _other, [], false, Token)
            : read;
        Assert.NotNull(pending);
        Assert.Equal(2, pending.Count(e => e.Subject == "plain"));
        Frame? last = null;
        foreach (var stored in pending.Where(e => e.Subject == "plain"))
        {
            var frame = Frame.Of(stored, before.Mark, NullLogger.Instance, second.Services.GetRequiredService<IRedactor>());
            Assert.NotNull(frame);
            Assert.True(stream.TryAdd(frame));
            last = frame;
        }

        // Rechecking the same frame after a replay wait must observe a later withdrawal.
        Assert.NotNull(last);
        Assert.True(stream.TryAdd(new CatchUp
        {
            Mark = before.Mark, From = before.Position, To = read[^1].Position, Topics = [read[^1].Topic], Safe = null, IsFirst = false,
        }));
        Assert.True(stream.TryAdd(last));
        Assert.True(stream.TryEnd(Frame.EndOfTime));
        await sender.Live.WithdrawAsync(id, Token);
        var beforeDrain = database.Count;
        await stream.RunAsync([], (_, _) => sender.Live.WithdrawAsync(kept, Token), Token);
        Assert.Equal(2, database.Count - beforeDrain);
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("gone", text, StringComparison.Ordinal);
        Assert.Contains("kept", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n'), line => line.Contains("kept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Interleaved_changes_keep_their_order_and_share_one_check_per_write_batch()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var services = world.First.Services;
        var database = new CountOpens(services.GetRequiredService<IDatabase>());
        using var store = new EventStore(database, services.GetRequiredService<global::Portaqor.Definitions.Registrations>());
        var streams = services.GetRequiredService<LiveStreams>();
        var before = streams.State!;
        await world.ExecuteAsync("""
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload, message_id)
            SELECT 'main', 'customers', 'main/customers/scope/topic/a', CASE WHEN i % 2 = 1 THEN 'message' ELSE 'changed' END,
                   CASE WHEN i % 2 = 1 THEN 'short' ELSE 'topic' END,
                   CASE WHEN i % 2 = 1 THEN jsonb_build_object('text', i) END,
                   CASE WHEN i % 2 = 1 THEN gen_random_uuid() END
              FROM generate_series(1, 128) i
            """);
        await Eventually.TrueAsync(async () => (await store.ReadAsync(before.Position, Token)).Events.Count >= 128);
        var read = (await store.ReadAsync(before.Position, Token)).Events;
        var reader = world.Call(_other);
        var http = new DefaultHttpContext();
        await using var output = new MemoryStream();
        http.Response.Body = output;
        var stream = new LiveStream(streams, http, new Receiver(reader.Site, reader.Originator, null), [], null);
        var expected = new StringBuilder();
        var redactor = services.GetRequiredService<IRedactor>();
        foreach (var stored in read)
        {
            var frame = Frame.Of(stored, before.Mark, NullLogger.Instance, redactor)!;
            Assert.True(stream.TryAdd(frame));
            if (stored != read[4]) expected.Append(Encoding.UTF8.GetString(frame.Bytes));
        }

        Assert.True(stream.TryEnd(Frame.EndOfTime));
        expected.Append(Encoding.UTF8.GetString(Frame.EndOfTime.Bytes));
        await world.ExecuteAsync("UPDATE portaqor.event SET expires_at = now() WHERE payload->>'text' = '5'");
        var start = database.Count;
        await stream.RunAsync([], (_, _) => throw new InvalidOperationException(), Token);
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(1, database.Count - start);
    }

    [Fact]
    public async Task A_poll_that_already_read_its_events_rechecks_them_after_waiting_for_a_job_list()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
        {
            Register(p);
            p.Job<Visit, None>("export").OnRecord("smp_case", input => input.VisitId, Privilege.Read)
                .Allow(Rule.Baseline()).ShownOn("case", Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value));
        });
        var second = await world.AddInstanceAsync();
        await using var stream = await world.OpenAsync(_other, _topics, on: second);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.Call(_sender).Live;
        var id = await live.SendToContactAsync("plain", _other, new Hint("withdrawn"), Token);
        await live.SendAsync("short", "topic", "a", new Hint("expired"), Token);
        await live.SendAsync("long", "topic", "a", new Hint("kept"), Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");

        // JSON polls read their replay first, then the job lists. Hold that second query while both messages become ineligible.
        await using var connection = await world.First.Services.GetRequiredService<IDatabase>().OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (var hold = new NpgsqlCommand("LOCK TABLE portaqor.job IN ACCESS EXCLUSIVE MODE", connection, transaction))
            await hold.ExecuteNonQueryAsync(Token);
        var poll = world.AskAsync(_other, [.. _topics, new { name = "case", key = Guid.NewGuid().ToString("D") }], after: before, on: second);
        await Eventually.TrueAsync(async () => await world.ScalarAsync("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid))
                              AND query LIKE '%SELECT t.topic, j.id, j.state%')
            """, new NpgsqlParameter<int> { TypedValue = connection.ProcessID }) is true);
        await live.WithdrawAsync(id, Token);
        await world.ExecuteAsync("UPDATE portaqor.event SET expires_at = now() WHERE subject = 'short'");
        await transaction.CommitAsync(Token);

        var (status, response) = await poll;
        Assert.Equal(200, status);
        Assert.DoesNotContain("withdrawn", response.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("expired", response.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("kept", response.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(["message", "changed"], response.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event").GetString()));
    }

    [Fact]
    public async Task A_withdrawal_participates_in_the_senders_unit_of_work()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var sender = world.System("customers", "partners");
        var id = await sender.Live.BroadcastAsync("everywhere", new Hint("all"), Token);
        var work = world.First.Services.GetRequiredService<WorkUnits>().Begin();
        await sender.InUnitOfWorkAsync(work, async () =>
        {
            await sender.Live.WithdrawAsync(id, Token);
            var pending = await sender.Live.BroadcastAsync("everywhere", new Hint("never"), Token);
            await sender.Live.WithdrawAsync(pending, Token);
            return true;
        });
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'everywhere'"));
        await work.CommitAsync(Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'everywhere'"));
    }

    [Fact]
    public async Task A_short_lifetime_stops_replay_even_before_sweep_and_does_not_move_the_floor()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        await using var stream = await world.OpenAsync(_other, _topics, on: second);
        await stream.UntilAsync("ready");
        var before = stream.Position;
        var live = world.Call(_sender).Live;
        await live.SendAsync("long", "topic", "a", new Hint("kept"), Token);
        await live.SendAsync("short", "topic", "a", new Hint("gone"), Token);
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        Assert.Equal(60, await world.ScalarAsync("SELECT extract(epoch FROM expires_at - created_at)::int FROM portaqor.event WHERE subject = 'short'"));
        await world.ExecuteAsync("UPDATE portaqor.event SET expires_at = now() WHERE subject = 'short'");
        await VerifyReplayAsync(world, second, before);
        await world.SweepAsync();
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE subject = 'short'"));
        await VerifyReplayAsync(world, second, before);
    }

    [Fact]
    public async Task A_shared_inbox_loses_its_payload_receipts_and_wakeups_on_all_destination_sites()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: Register);
        var second = await world.AddInstanceAsync();
        var store = second.Services.GetRequiredService<NotificationStore>();
        var live = world.Call(_sender).Live;
        var id = await live.SendAsync("inbox", "shared", "a", new Hint("gone"), Token);
        var site = world.Call(_other, second, "partners").Site;
        Assert.Single(await store.ClaimAsync(site, _other, [], [new NoticeFilter("inbox", "shared", "a")], Token));
        await world.Call(_sender, second, "partners").Live.WithdrawAsync(id, Token);
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification"));
        await live.WithdrawAsync(id, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification_receipt"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification"));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'notice'"));

        await live.SendAsync("inbox", "shared", "a", new Hint("expired"), Token);
        await world.ExecuteAsync("UPDATE portaqor.notification SET expires_at = now()");
        Assert.Empty(await store.ClaimAsync(site, _other, [], [new NoticeFilter("inbox", "shared", "a")], Token));
        await store.RunBatchAsync(Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.notification"));
    }

    private async Task VerifyReplayAsync(EchoWorld world, Product second, string? before)
    {
        await using var replay = await world.OpenAsync(_other, _topics, after: before, on: second);
        await replay.UntilAsync("changed");
        Assert.Equal("long", Assert.Single(replay.Events, e => e.Event == "message").Text("type"));
        var poll = (await world.AskAsync(_other, _topics, after: before, on: second)).Body;
        Assert.Equal(["message", "changed"], poll.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event").GetString()));
        Assert.DoesNotContain("gone", poll.GetRawText(), StringComparison.Ordinal);
    }

    private sealed class CountOpens(IDatabase database) : IDatabase
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public NpgsqlDataSource Source => database.Source;

        public NpgsqlDataSource Unprepared => database.Unprepared;

        public bool IsAvailable => database.IsAvailable;

        public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return database.OpenAsync(cancellationToken);
        }
    }
}
