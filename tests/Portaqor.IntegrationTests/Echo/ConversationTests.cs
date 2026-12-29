using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ConversationTests(PostgresFixture postgres)
{
    private static readonly object[] Order = [new { name = "order", key = "a" }];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<EchoWorld> StartAsync(Dictionary<string, string?>? settings = null, ConversationHistory history = ConversationHistory.SinceJoin) => EchoWorld.StartAsync(postgres, settings, register: p =>
    {
        p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
            .Conversations<Comment>(keep: 2, idle: TimeSpan.FromMinutes(1), options: new() { History = history }).LeaveAfter(TimeSpan.FromSeconds(2));
    });

    [Fact]
    public async Task A_newcomer_only_sees_entries_after_joining_with_the_two_argument_registration()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromMinutes(1)).LeaveAfter(TimeSpan.Zero));
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        await RequestAsync(other);
        await RequestAsync(first, "send", id: id, request: Guid.NewGuid(), data: new { text = "earlier" });
        var reply = await RequestAsync(other, "send", id: id, request: Guid.NewGuid(), data: new { text = "reply" });
        Assert.Equal(2, reply.GetProperty("entries").GetArrayLength());
        await b.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Single((await RequestAsync(first)).GetProperty("viewers").EnumerateArray()));

        var second = await world.AddInstanceAsync();
        await using var c = await world.OpenAsync(cam, Order, on: second);
        await c.UntilAsync("ready");
        using var late = world.Client(cam, on: second);
        var joined = await RequestAsync(late);
        Assert.Equal(id, joined.GetProperty("id").GetGuid());
        Assert.Empty(joined.GetProperty("entries").EnumerateArray());
        Assert.Equal(0, joined.GetProperty("unread").GetInt32());
        await RequestAsync(first, "send", id: id, request: Guid.NewGuid(), data: new { text = "after" });
        var visible = await RequestAsync(late);
        var entry = Assert.Single(visible.GetProperty("entries").EnumerateArray());
        Assert.Equal(1, entry.GetProperty("sequence").GetInt32());
        Assert.Equal("after", entry.GetProperty("data").GetProperty("text").GetString());
        Assert.Equal(1, visible.GetProperty("unread").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_last_tab_ends_a_pair_at_departure_even_without_the_periodic_sweep(int seconds)
    {
        await using var world = await EchoWorld.StartAsync(postgres, without: [typeof(RetentionRunner)], register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromHours(1), new ConversationOptions { MinParticipants = 2 })
                .LeaveAfter(TimeSpan.FromSeconds(seconds)));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        var also = await world.OpenAsync(ben, Order, on: await world.AddInstanceAsync());
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), also.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        await RequestAsync(other);
        await RequestAsync(first, "send", id: id, request: Guid.NewGuid(), data: new { text = "pair" });
        await b.DisposeAsync();
        const string Active = "SELECT count(*) FROM portaqor.live_presence WHERE expires_at > now()";
        await Eventually.PassesAsync(async () => Assert.Equal(2L, await world.ScalarAsync(Active)));
        Assert.Equal(2L, await CountAsync(world));
        await also.DisposeAsync();
        if (seconds > 0)
        {
            await Eventually.PassesAsync(async () => Assert.True(Assert.IsType<bool>(await world.ScalarAsync(
                "SELECT min(expires_at) BETWEEN now() AND now() + interval '1 second' FROM portaqor.live_presence WHERE expires_at > now()"))));
            Assert.Equal(2L, await CountAsync(world));
        }

        await Eventually.PassesAsync(async () => Assert.Equal(1L, await world.ScalarAsync(Active)));
        if (seconds == 0) Assert.Equal(0L, await CountAsync(world));
        await Eventually.TrueAsync(async () => Equals(0L, await CountAsync(world)), TimeSpan.FromSeconds(1), "ending a pair at lease expiry");
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_entry"));
    }

    [Fact]
    public async Task Private_first_access_minimum_counts_joined_visits_and_all_recipients_can_be_required()
    {
        var policy = new ConversationOptions
        {
            History = ConversationHistory.SinceJoin, Invitation = ConversationInvitation.JoinOnFirstUse,
            MinParticipants = 2, RequireAllRecipients = true, ShowTime = false,
        };
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromMinutes(1), _ => policy)
                .LeaveAfter(TimeSpan.Zero));
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        var c = await world.OpenAsync(cam, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        using var late = world.Client(cam);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var last = (await RequestAsync(late)).GetProperty("me").GetGuid();
        Guid[] to = [left, right, last];
        var id = (await RequestAsync(first, "open", to)).GetProperty("id").GetGuid();
        Task<JsonElement> SendAsync(int expected = 200) =>
            RequestAsync(first, "send", to, id, Guid.NewGuid(), new { text = "message" }, expected: expected);
        Assert.Equal("too_few_participants", (await SendAsync(409)).GetProperty("reason").GetString());
        await RequestAsync(other, viewers: to);
        var sent = await SendAsync();
        Assert.False(sent.GetProperty("entries")[0].TryGetProperty("at", out _));
        await c.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(2, (await RequestAsync(first)).GetProperty("viewers").GetArrayLength()));
        Assert.Equal("viewer_left", (await SendAsync(409)).GetProperty("reason").GetString());
        policy = policy with { RequireAllRecipients = false };
        Assert.Equal(2, (await SendAsync()).GetProperty("entries").GetArrayLength());
        Assert.Equal(2, (await RequestAsync(other, viewers: to)).GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task Private_send_needs_another_recipient_after_the_leave_delay()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        Guid[] to = [(await RequestAsync(other)).GetProperty("me").GetGuid()];
        var id = (await RequestAsync(first, "open", to)).GetProperty("id").GetGuid();
        await b.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Single((await RequestAsync(first)).GetProperty("viewers").EnumerateArray()));
        var refusal = await RequestAsync(first, "send", to, id, Guid.NewGuid(), new { text = "lost" }, expected: 409);
        Assert.Equal("viewer_left", refusal.GetProperty("reason").GetString());
        Assert.Empty((await RequestAsync(first, viewers: to)).GetProperty("entries").EnumerateArray());
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_send"));
    }

    [Fact]
    public async Task A_send_appends_one_server_timed_entry_and_plain_reads_do_not_wait_for_a_writer()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        await using var a = await world.OpenAsync(ada, Order);
        await a.UntilAsync("ready");
        using var client = world.Client(ada);
        var id = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        var start = (DateTime)(await world.ScalarAsync("SELECT clock_timestamp()"))!;
        Task<JsonElement> SendAsync() => RequestAsync(client, "send", id: id, request: Guid.NewGuid(), data: new { text = new string('s', 3800) });
        var snapshot = await SendAsync();
        var at = snapshot.GetProperty("entries")[0].GetProperty("at").GetDateTimeOffset().UtcDateTime;
        var end = (DateTime)(await world.ScalarAsync("SELECT clock_timestamp()"))!;
        Assert.InRange(at, start, end);
        Assert.Equal(at, await world.ScalarAsync("SELECT at FROM portaqor.conversation_entry"));
        const string Original = "SELECT ctid::text FROM portaqor.conversation_entry WHERE sequence = 1";
        var first = await world.ScalarAsync(Original);
        await SendAsync();
        await RequestAsync(client, "mark", id: id, through: 2);
        Assert.Equal(first, await world.ScalarAsync(Original));
        Assert.True((bool)(await world.ScalarAsync("SELECT octet_length(content) < 1024 FROM portaqor.conversation"))!);
        Assert.True((bool)(await world.ScalarAsync("SELECT relpersistence = 'u' FROM pg_class WHERE oid = 'portaqor.conversation_entry'::regclass"))!);
        await using (var connection = new Npgsql.NpgsqlConnection(world.Database))
        {
            await connection.OpenAsync(Token);
            await using var transaction = await connection.BeginTransactionAsync(Token);
            await using var command = new Npgsql.NpgsqlCommand("SELECT id FROM portaqor.conversation FOR UPDATE", connection);
            Assert.Equal(id, await command.ExecuteScalarAsync(Token));
            var reads = await Task.WhenAll(RequestAsync(client), RequestAsync(client)).WaitAsync(TimeSpan.FromSeconds(5), Token);
            foreach (var read in reads)
                Assert.Equal(at, read.GetProperty("entries")[0].GetProperty("at").GetDateTimeOffset().UtcDateTime);
        }

        await SendAsync();
        Assert.Null(await world.ScalarAsync(Original));
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_entry"));
        await RequestAsync(client, "end", id: id);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation_entry"));
    }

    [Fact]
    public async Task A_new_viewer_cannot_revive_a_room_below_its_minimum()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromMinutes(1), new ConversationOptions { MinParticipants = 2, History = ConversationHistory.Retained })
                .LeaveAfter(TimeSpan.Zero));
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        var id = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var snapshot = await RequestAsync(first, "send", id: id, request: Guid.NewGuid(), data: new { text = "private" });
        await b.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Single((await RequestAsync(first)).GetProperty("viewers").EnumerateArray()));
        await using var c = await world.OpenAsync(cam, Order, on: await world.AddInstanceAsync());
        await c.UntilAsync("ready");
        using var late = world.Client(cam);
        var read = await RequestAsync(late);
        Assert.Empty(read.GetProperty("entries").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("id").ValueKind);
        var stale = await RequestAsync(first, revision: snapshot.GetProperty("revision").GetGuid(), seenAs: snapshot.GetProperty("me").GetGuid());
        Assert.Empty(stale.GetProperty("entries").EnumerateArray());
        await RequestAsync(first, "send", id: id, request: Guid.NewGuid(), data: new { text = "stale" }, expected: 409);
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
        var next = (await RequestAsync(late, "open")).GetProperty("id").GetGuid();
        Assert.NotEqual(id, next);
    }

    [Fact]
    public async Task Private_history_can_start_at_first_access_without_a_leak_through_an_invitation_or_a_conditional_read()
    {
        var policy = new ConversationOptions
        {
            History = ConversationHistory.SinceJoin, Invitation = ConversationInvitation.JoinOnFirstUse,
            KeepAtMost = 1, IdleAtMost = TimeSpan.FromSeconds(20),
        };
        var current = policy;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(3, TimeSpan.FromMinutes(1), address => address.Key == "a" ? current : new ConversationOptions { History = ConversationHistory.Retained }));
        var second = await world.AddInstanceAsync();
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        object[] keys = [.. Order, new { name = "order", key = "b" }];
        await using var a = await world.OpenAsync(ada, keys);
        await using var b = await world.OpenAsync(ben, keys, on: second);
        await using var c = await world.OpenAsync(cam, keys);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: second);
        using var third = world.Client(cam);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var last = (await RequestAsync(third)).GetProperty("me").GetGuid();
        Guid[] selected = [left, right, last];
        var room = (await RequestAsync(first, "open", selected)).GetProperty("id").GetGuid();
        Task<JsonElement> SendAsync(string text) => RequestAsync(first, "send", selected, room, Guid.NewGuid(), new { text });
        var before = await SendAsync("earlier");
        var revision = before.GetProperty("revision").GetGuid();

        // Discovering an invitation must not join it, even via the snapshot sent with a public write.
        Assert.Equal(1, await world.ScalarAsync("SELECT cardinality(participants) FROM portaqor.conversation"));
        Assert.Equal(3, await world.ScalarAsync("SELECT cardinality(contacts) FROM portaqor.conversation"));
        Assert.True((bool)(await world.ScalarAsync("SELECT expires_at <= now() + interval '20 seconds' FROM portaqor.conversation"))!);
        var invitation = Assert.Single((await RequestAsync(other)).GetProperty("private").EnumerateArray());
        Assert.Equal(selected.Order(), invitation.EnumerateArray().Select(e => e.GetGuid()));
        var opened = await RequestAsync(other, "open");
        Assert.Equal(invitation.GetRawText(), opened.GetProperty("private")[0].GetRawText());

        current = policy with { Invitation = ConversationInvitation.JoinWhenInvited };
        Assert.Empty((await RequestAsync(other)).GetProperty("private").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(other, viewers: selected)).GetProperty("id").ValueKind);
        current = policy;
        var joined = await RequestAsync(other, viewers: selected, revision: revision, seenAs: right);
        Assert.Empty(joined.GetProperty("entries").EnumerateArray());
        Assert.Equal(0, joined.GetProperty("unread").GetInt32());
        Assert.False(joined.TryGetProperty("unchanged", out _));
        var again = await RequestAsync(other, viewers: selected, revision: joined.GetProperty("revision").GetGuid(), seenAs: right);
        Assert.True(again.GetProperty("unchanged").GetBoolean());
        var note = await SendAsync("one");
        Assert.Single(note.GetProperty("entries").EnumerateArray());
        var visible = await RequestAsync(other, viewers: selected);
        Assert.Equal(1, Assert.Single(visible.GetProperty("entries").EnumerateArray()).GetProperty("sequence").GetInt32());
        Assert.Equal(1, visible.GetProperty("unread").GetInt32());
        var late = await RequestAsync(third, "open", selected);
        Assert.Empty(late.GetProperty("entries").EnumerateArray());
        await SendAsync("two");
        Assert.Equal(1, (await RequestAsync(third, viewers: selected)).GetProperty("entries")[0].GetProperty("sequence").GetInt32());

        // The second key keeps the registration's limits.
        var normal = (await RequestAsync(first, "open", key: "b")).GetProperty("id").GetGuid();
        for (var i = 0; i < 2; i++)
            await RequestAsync(first, "send", id: normal, request: Guid.NewGuid(), data: new { text = "normal" }, key: "b");
        Assert.Equal(2, (await RequestAsync(other, key: "b")).GetProperty("entries").GetArrayLength());
        current = policy with { KeepAtMost = 4 };
        await RequestAsync(other, viewers: selected, expected: 403);
        current = policy with { IdleAtMost = TimeSpan.FromMinutes(2) };
        await RequestAsync(other, viewers: selected, expected: 403);
        current = policy;
        await RequestAsync(first, "open", [last]); // This invitation is never read.
        var data = world.First.Services.GetRequiredService<ContactData>();
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), cam, _ => { }, Token);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation WHERE cardinality(audience) > 2"));
        Assert.Empty((await RequestAsync(first)).GetProperty("private").EnumerateArray());
    }

    [Fact]
    public async Task History_depends_on_the_key_and_continuous_visit_and_never_leaks_in_sequences_or_marks()
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(3, TimeSpan.FromMinutes(1), address => address.Key switch
                {
                    "a" => new ConversationOptions { History = ConversationHistory.SinceJoin, End = ConversationEnd.Starter },
                    "b" => new ConversationOptions { History = ConversationHistory.Retained },
                    _ => null,
                }).LeaveAfter(TimeSpan.FromSeconds(2)));
        var second = await world.AddInstanceAsync();
        object[] keys = [.. Order, new { name = "order", key = "b" }, new { name = "order", key = "c" }];
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, keys);
        var b = await world.OpenAsync(ben, keys, on: second);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: second);
        using var tab = world.Client(ben);
        await RequestAsync(other, key: "c", expected: 403);
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var publicRoom = (await RequestAsync(first, "open", key: "b")).GetProperty("id").GetGuid();
        async Task SendAsync(string text) => await RequestAsync(first, "send", id: room, request: Guid.NewGuid(), data: new { text });
        await SendAsync("earlier");
        await SendAsync("private");
        await RequestAsync(first, "send", id: publicRoom, request: Guid.NewGuid(), data: new { text = "welcome" }, key: "b");
        Assert.Contains("welcome", (await RequestAsync(other, key: "b")).GetRawText(), StringComparison.Ordinal);

        // Both tabs race to join. Merely having the record open did not join the room.
        foreach (var answer in await Task.WhenAll(RequestAsync(other), RequestAsync(tab, "open")))
        {
            Assert.Empty(answer.GetProperty("entries").EnumerateArray());
            Assert.Equal(0, answer.GetProperty("unread").GetInt32());
        }
        await RequestAsync(tab, "end", id: room, expected: 403);
        await RequestAsync(tab, "mark", id: room, through: 1, expected: 400);
        await SendAsync("visible");
        var visible = await RequestAsync(other);
        var me = visible.GetProperty("me").GetGuid();
        Assert.Equal(1, Assert.Single(visible.GetProperty("entries").EnumerateArray()).GetProperty("sequence").GetInt32());
        Assert.Equal(1, visible.GetProperty("unread").GetInt32());
        Assert.DoesNotContain("earlier", visible.GetRawText(), StringComparison.Ordinal);
        await RequestAsync(tab, "mark", id: room, through: 1);
        Assert.Equal(0, (await RequestAsync(other)).GetProperty("unread").GetInt32());
        var sent = await RequestAsync(other, "send", id: room, request: Guid.NewGuid(), data: new { text = "reply" });
        Assert.Equal([1, 2], sent.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("sequence").GetInt32()));
        Assert.True((await RequestAsync(tab, revision: sent.GetProperty("revision").GetGuid(), seenAs: me)).GetProperty("unchanged").GetBoolean());

        await b.DisposeAsync();
        var reloaded = await world.OpenAsync(ben, keys);
        await reloaded.UntilAsync("ready");
        Assert.Equal(me, (await RequestAsync(other)).GetProperty("me").GetGuid());
        await reloaded.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Single((await RequestAsync(first)).GetProperty("viewers").EnumerateArray()));
        await SendAsync("while away");
        await using var returned = await world.OpenAsync(ben, keys, on: second);
        await returned.UntilAsync("ready");
        var again = await RequestAsync(other, revision: sent.GetProperty("revision").GetGuid(), seenAs: me);
        Assert.NotEqual(me, again.GetProperty("me").GetGuid());
        Assert.Empty(again.GetProperty("entries").EnumerateArray());
        await RequestAsync(first, "end", id: room);
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(other)).GetProperty("id").ValueKind);
    }

    [Fact]
    public async Task A_private_invitation_starts_at_selection_and_host_limits_apply_to_every_action()
    {
        var policy = new ConversationOptions
        {
            History = ConversationHistory.SinceJoin, Audience = ConversationAudience.PrivateOnly,
            End = ConversationEnd.Automatic, MaxPrivateParticipants = 2, MaxPrivateConversations = 1, MaxMessageBytes = 50, TrackUnread = false,
        };
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn()).Conversations<Comment>(3, TimeSpan.FromMinutes(1), policy));
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await using var c = await world.OpenAsync(cam, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        using var third = world.Client(cam);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var last = (await RequestAsync(third)).GetProperty("me").GetGuid();
        await RequestAsync(first, "open", expected: 403);
        await RequestAsync(first, "open", [right, last], expected: 400);
        var room = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(first, "open", [last], expected: 429);
        await RequestAsync(first, "send", [right], room, Guid.NewGuid(), new { text = new string('x', 55) }, expected: 400);
        await RequestAsync(first, "send", [right], room, Guid.NewGuid(), new { text = "first" });
        var invitation = Assert.Single((await RequestAsync(other)).GetProperty("private").EnumerateArray());
        Assert.Equal(2, invitation.GetArrayLength());
        var answer = await RequestAsync(other, viewers: [left]);
        Assert.Single(answer.GetProperty("entries").EnumerateArray());
        Assert.Equal(0, answer.GetProperty("unread").GetInt32());
        await RequestAsync(other, "mark", [left], room, through: 1, expected: 403);
        await RequestAsync(first, "end", [right], room, expected: 403);
        Assert.Empty((await RequestAsync(third)).GetProperty("private").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unjoined_viewer_cannot_keep_a_since_join_conversation_alive(bool invited)
    {
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromMinutes(1), new ConversationOptions
                {
                    History = ConversationHistory.SinceJoin, Invitation = ConversationInvitation.JoinOnFirstUse,
                })
                .LeaveAfter(TimeSpan.FromSeconds(1)));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        Guid[]? audience = invited ? [(await RequestAsync(first)).GetProperty("me").GetGuid(), (await RequestAsync(other)).GetProperty("me").GetGuid()] : null;
        var room = (await RequestAsync(first, "open", audience)).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", audience, room, Guid.NewGuid(), new { text = "one" });
        if (invited) Assert.Single((await RequestAsync(other)).GetProperty("private").EnumerateArray());
        await RequestAsync(other, "end", audience, room, expected: 409);
        await a.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
        Assert.Empty((await RequestAsync(other)).GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task Changing_the_policy_cannot_reveal_or_modify_another_rooms_backlog()
    {
        var restricted = new ConversationOptions { History = ConversationHistory.SinceJoin };
        ConversationOptions? active = restricted;
        await using var world = await EchoWorld.StartAsync(postgres, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(5, TimeSpan.FromMinutes(1), _ => active));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben, on: await world.AddInstanceAsync());
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var sent = await RequestAsync(first, "send", id: room, request: Guid.NewGuid(), data: new { text = "earlier" });
        var revision = sent.GetProperty("revision").GetGuid();
        var me = sent.GetProperty("me").GetGuid();
        async Task<JsonElement> PollAsync(int expected = 200) =>
            await RequestAsync(other, expected: expected, revision: revision, seenAs: me);
        active = null;
        await PollAsync(403);
        active = restricted with { MaxViewers = 0 };
        await PollAsync(403);
        active = restricted with { MaxViewers = 1 };
        await PollAsync(429);
        active = restricted with { Audience = ConversationAudience.PrivateOnly };
        Assert.Equal(JsonValueKind.Null, (await PollAsync()).GetProperty("id").ValueKind);
        active = restricted with { Audience = ConversationAudience.EveryoneOnly };
        await RequestAsync(other, "open", [me], expected: 403);
        // An older host can address only rooms without reserved viewer references.
        active = new ConversationOptions { History = ConversationHistory.Retained };
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.conversation WHERE cardinality(audience) = 0"));
        Assert.Equal(JsonValueKind.Null, (await PollAsync()).GetProperty("id").ValueKind);
        await RequestAsync(other, "end", id: room, expected: 409);
        await RequestAsync(other, "read", [Guid.Empty], expected: 400);

        active = restricted;
        var join = PollAsync();
        var send = RequestAsync(first, "send", id: room, request: Guid.NewGuid(), data: new { text = "racing" });
        await Task.WhenAll(join, send);
        Assert.Empty((await join).GetProperty("entries").EnumerateArray());
        var racing = await RequestAsync(other);
        Assert.DoesNotContain("earlier", racing.GetRawText(), StringComparison.Ordinal);
        Assert.InRange(racing.GetProperty("unread").GetInt32(), 0, 1);
        await RequestAsync(first, "send", id: room, request: Guid.NewGuid(), data: new { text = "after" });
        var final = await RequestAsync(other);
        Assert.Contains("after", final.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("earlier", final.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, final.GetProperty("entries")[0].GetProperty("sequence").GetInt32());
        var data = world.First.Services.GetRequiredService<ContactData>();
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        Assert.Equal(0L, await CountAsync(world));
    }

    [Theory]
    [InlineData(ConversationHistory.Retained)]
    [InlineData(ConversationHistory.SinceJoin)]
    public async Task Repeated_reads_avoid_transferring_the_backlog(ConversationHistory history)
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true, register: p =>
            p.Scope("order").WithoutRecord("An order in the test.").Allow(Rule.SignedIn())
                .Conversations<Comment>(keep: 100, idle: TimeSpan.FromMinutes(5), options: new() { History = history }));
        var ada = Guid.NewGuid();
        await using var a = await world.OpenAsync(ada, Order);
        await a.UntilAsync("ready");
        using var client = world.Client(ada);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        for (var index = 0; index < 100; index++)
            await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = new string('x', 3900) });
        var snapshot = await RequestAsync(client);
        object request = snapshot.TryGetProperty("revision", out var revision)
            ? new { scope = "order", key = "a", action = "read", revision, seenAs = snapshot.GetProperty("me") }
            : new { scope = "order", key = "a", action = "read" };

        async Task<int> PollAsync()
        {
            using var response = await client.PostAsJsonAsync("/v1/customers/conversation", request, Token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadAsByteArrayAsync(Token)).Length;
        }

        for (var i = 0; i < 10; i++) await PollAsync();
        const int Samples = 80;
        var before = GC.GetTotalAllocatedBytes();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var bytes = 0;
        for (var i = 0; i < Samples; i++) bytes += await PollAsync();
        var message = $"Chat {history} samples {Samples}, mean bytes {bytes / Samples}, ms {clock.Elapsed.TotalMilliseconds / Samples}, allocated bytes {(GC.GetTotalAllocatedBytes() - before) / Samples}";
        TestContext.Current.TestOutputHelper!.WriteLine(message);
        Assert.True(bytes < Samples * 512, message);
    }

    [Fact]
    public async Task A_conditional_read_rechecks_access_and_returns_new_viewers_groups_and_marks()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await a.UntilAsync("ready");
        using var first = world.Client(ada);
        var original = await RequestAsync(first, "open");
        var room = original.GetProperty("id").GetGuid();
        var me = original.GetProperty("me").GetGuid();
        var revision = original.GetProperty("revision").GetGuid();
        Task<JsonElement> PollAsync(int expected = 200) => RequestAsync(first, expected: expected, revision: revision, seenAs: me);
        Assert.True((await PollAsync()).GetProperty("unchanged").GetBoolean());
        await RequestAsync(first, revision: revision, expected: 400);
        await RequestAsync(first, seenAs: me, expected: 400);
        await RequestAsync(first, "end", id: room, revision: revision, seenAs: me, expected: 400);
        world.Rules.Refuse(ada, "order/a");
        await PollAsync(expected: 403);
        world.Rules.Allow(ada, "order/a");
        await using var b = await world.OpenAsync(ben, Order);
        await b.UntilAsync("ready");
        var second = await world.AddInstanceAsync();
        using var other = world.Client(ben, on: second);
        var changed = await PollAsync();
        Assert.True(changed.GetProperty("unchanged").GetBoolean());
        Assert.Equal(2, changed.GetProperty("viewers").GetArrayLength());
        await RequestAsync(other, "open", [me]);
        Assert.Single((await PollAsync()).GetProperty("private").EnumerateArray());
        var joined = await RequestAsync(other, revision: revision, seenAs: me);
        Assert.Empty(joined.GetProperty("entries").EnumerateArray());
        await RequestAsync(other, "send", id: room, request: Guid.NewGuid(), data: new { text = "a" });
        var sent = await PollAsync();
        Assert.Equal(1, sent.GetProperty("unread").GetInt32());
        revision = sent.GetProperty("revision").GetGuid();
        Assert.True((await PollAsync()).GetProperty("unchanged").GetBoolean());
        using var tab = world.Client(ada, on: second);
        await RequestAsync(tab, "mark", id: room, through: 1);
        var marked = await PollAsync();
        Assert.Equal(0, marked.GetProperty("unread").GetInt32());
        revision = marked.GetProperty("revision").GetGuid();
        await RequestAsync(other, "end", id: room);
        var ended = await PollAsync();
        Assert.Empty(ended.GetProperty("entries").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, ended.GetProperty("id").ValueKind);
        var data = world.First.Services.GetRequiredService<ContactData>();
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ada, _ => { }, Token);
        await PollAsync(expected: 409);
    }

    [Fact]
    public async Task Private_conversations_have_no_public_hint_or_contact_id_and_marks_and_end_reach_the_other_instance()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();
        var (ada, ben, cam) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order, on: second);
        await using var c = await world.OpenAsync(cam, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada, on: second);
        using var other = world.Client(ben);
        using var tab = world.Client(ben, on: second);
        using var third = world.Client(cam);
        var left = (await RequestAsync(first)).GetProperty("me").GetGuid();
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        Guid[] pair = [left, right];
        var before = (await RequestAsync(third)).GetRawText();
        var position = c.Position;
        var cursor = await world.ScalarAsync("SELECT count(*) FROM portaqor.event");
        var room = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        var request = Guid.NewGuid();
        await RequestAsync(first, "send", [right], room, request, new { text = "private" });
        var answer = await RequestAsync(other, viewers: [left]);
        foreach (var contact in new[] { ada, ben, cam }) Assert.DoesNotContain(contact.ToString(), answer.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("private", answer.GetProperty("entries")[0].GetProperty("data").GetProperty("text").GetString());
        Assert.Equal(1, answer.GetProperty("unread").GetInt32());
        var revision = answer.GetProperty("revision").GetGuid();
        Assert.True((await RequestAsync(tab, viewers: pair, revision: revision, seenAs: right)).GetProperty("unchanged").GetBoolean());
        var stranger = await RequestAsync(third, viewers: pair, revision: revision, seenAs: right);
        Assert.Empty(stranger.GetProperty("entries").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, stranger.GetProperty("id").ValueKind);
        Assert.Equal(1, (await RequestAsync(tab)).GetProperty("private").GetArrayLength());
        await RequestAsync(other, "mark", pair, room, through: 1);
        Assert.Equal(0, (await RequestAsync(tab, viewers: pair)).GetProperty("unread").GetInt32());
        Assert.Equal(before, (await RequestAsync(third)).GetRawText());
        Assert.Empty((await RequestAsync(third, viewers: pair)).GetProperty("entries").EnumerateArray());
        await RequestAsync(third, "send", pair, room, request, new { text = "extra" }, expected: 409);
        await RequestAsync(third, "mark", pair, room, through: 1, expected: 409);
        await RequestAsync(third, "end", pair, room, expected: 409);
        var replay = await world.AskAsync(cam, Order, after: position, on: second);
        Assert.Equal(200, replay.Status);
        Assert.Empty(replay.Body.GetProperty("events").EnumerateArray());
        Assert.Equal(cursor, await world.ScalarAsync("SELECT count(*) FROM portaqor.event"));
        Assert.DoesNotContain("private", c.Raw, StringComparison.Ordinal);
        await RequestAsync(other, "end", [left], room);
        Assert.Empty((await RequestAsync(first, viewers: pair)).GetProperty("entries").EnumerateArray());
        await RequestAsync(first, "send", pair, room, request, new { text = "private" }, expected: 409);
        Assert.Equal(0L, await CountAsync(world));
        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM pg_class WHERE relnamespace = 'portaqor'::regnamespace AND relname IN ('conversation', 'conversation_send') AND relpersistence = 'u'"));
    }

    [Fact]
    public async Task Concurrent_sends_have_one_order_replays_survive_eviction_and_old_marks_and_ends_cannot_damage_newer_work()
    {
        await using var world = await StartAsync(history: ConversationHistory.Retained);
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var second = world.Client(ben, on: await world.AddInstanceAsync());
        var room = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        var request = Guid.NewGuid();
        async Task SendAsync(HttpClient client, Guid key) => await RequestAsync(client, "send", id: room, request: key, data: new { text = "one" });
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SendAsync(first, request)));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SendAsync(i % 2 == 0 ? first : second, Guid.NewGuid())));
        await SendAsync(first, request);
        var entries = (await RequestAsync(second)).GetProperty("entries");
        Assert.Equal([8, 9], entries.EnumerateArray().Select(e => e.GetProperty("sequence").GetInt32()));
        var expiry = await world.ScalarAsync("SELECT expires_at FROM portaqor.conversation");
        await RequestAsync(first, "mark", id: room, through: 9);
        await RequestAsync(first, "mark", id: room, through: 1);
        Assert.Equal(0, (await RequestAsync(first)).GetProperty("unread").GetInt32());
        Assert.Equal(expiry, await world.ScalarAsync("SELECT expires_at FROM portaqor.conversation"));
        await RequestAsync(first, "end", id: room);
        var next = (await RequestAsync(first, "open")).GetProperty("id").GetGuid();
        Assert.NotEqual(room, next);
        await RequestAsync(first, "end", id: room, expected: 409);
        Assert.Equal(next, (await RequestAsync(second)).GetProperty("id").GetGuid());
        await world.ExecuteAsync("UPDATE portaqor.conversation SET expires_at = now()");
        Assert.Equal(JsonValueKind.Null, (await RequestAsync(second)).GetProperty("id").ValueKind);
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
    }

    [Fact]
    public async Task Only_current_authorized_viewers_can_act_and_only_valid_values_in_the_right_scope()
    {
        await using var world = await StartAsync();
        var ada = Guid.NewGuid();
        using var client = world.Client(ada);
        await RequestAsync(client, expected: 409);
        await using var stream = await world.OpenAsync(ada, [.. Order, new { name = "order", key = "b" }]);
        await stream.UntilAsync("ready");
        var foreign = (await RequestAsync(client, key: "b")).GetProperty("me").GetGuid();
        await RequestAsync(client, "open", [foreign], expected: 409);
        await RequestAsync(client, "open", [], expected: 400);
        await RequestAsync(client, "open", [Guid.NewGuid()], expected: 409);
        await RequestAsync(client, scope: "topic", expected: 403);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "a", extra = true }, expected: 400);
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = new string('a', 5000) }, expected: 400);
        await RequestAsync(client, "send", id: room, data: new { text = "a" }, expected: 400);
        world.Rules.Refuse(ada, "order/a");
        await RequestAsync(client, expected: 403);
        await RequestAsync(client, "open", expected: 403);
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "hidden" }, expected: 403);
        await RequestAsync(client, "mark", id: room, through: 0, expected: 403);
        await RequestAsync(client, "end", id: room, expected: 403);
        world.Rules.Allow(ada, "order/a");
        world.Rules.Unclear = "order/a";
        await RequestAsync(client, expected: 503);
        world.Rules.Unclear = null;
        Assert.Empty((await RequestAsync(client)).GetProperty("entries").EnumerateArray());
    }

    [Fact]
    public async Task A_reload_keeps_a_private_room_but_an_unrelated_viewer_cannot_keep_it_after_the_final_close()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var a = await world.OpenAsync(ada, Order);
        var b = await world.OpenAsync(ben, Order);
        var second = await world.AddInstanceAsync();
        await using var c = await world.OpenAsync(Guid.NewGuid(), Order, on: second);
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), c.UntilAsync("ready"));
        using var first = world.Client(ada);
        using var other = world.Client(ben);
        var right = (await RequestAsync(other)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(first, "open", [right])).GetProperty("id").GetGuid();
        await RequestAsync(first, "send", [right], room, Guid.NewGuid(), new { text = "one" });
        await a.DisposeAsync();
        await b.DisposeAsync();
        var again = await world.OpenAsync(ada, Order, on: second);
        await again.UntilAsync("ready");
        await Task.Delay(TimeSpan.FromMilliseconds(2400), Token);
        Assert.Equal(room, (await RequestAsync(first, viewers: [right])).GetProperty("id").GetGuid());

        await again.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(0L, await CountAsync(world)));
    }

    [Fact]
    public async Task Conversation_actions_share_the_rate_limit_even_on_reads()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Limits:PerMinute"] = "2" });
        var ada = Guid.NewGuid();
        await using var stream = await world.OpenAsync(ada, Order);
        await stream.UntilAsync("ready");
        using var client = world.Client(ada);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { text = "one" });
        var refusal = await RequestAsync(client, expected: 429);
        Assert.Equal("limited", refusal.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_remaining_instance_cleans_up_after_a_kill()
    {
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var first = await cluster.StartHostAsync();
        var second = await cluster.StartHostAsync();
        var ada = cluster.AddContact();
        using var display = cluster.Client(first.Url, ada);
        await using var stream = await PageStream.OpenAsync(display, "customers", new { scopes = Order, jobs = Array.Empty<Guid>() });
        await stream.UntilAsync("ready");
        using var client = cluster.Client(second.Url, ada);
        var room = (await RequestAsync(client, "open")).GetProperty("id").GetGuid();
        await RequestAsync(client, "send", id: room, request: Guid.NewGuid(), data: new { status = "busy" });
        const string Count = "SELECT (SELECT count(*) FROM portaqor.conversation) + (SELECT count(*) FROM portaqor.conversation_send)";
        Assert.Equal(2L, await cluster.ScalarAsync<long>(Count));
        await first.KillAsync();
        await Eventually.TrueAsync(async () => await cluster.ScalarAsync<long>(Count) == 0, TimeSpan.FromSeconds(55), "deleting an abandoned conversation");
    }

    [Fact]
    public async Task Erasing_a_recipient_ends_only_their_conversations_in_that_environment_and_exports_omit_private_notes()
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var a = await world.OpenAsync(ada, Order);
        await using var b = await world.OpenAsync(ben, Order);
        await using var other = await world.OpenAsync(ben, Order, site: "shop");
        await Task.WhenAll(a.UntilAsync("ready"), b.UntilAsync("ready"), other.UntilAsync("ready"));
        using var author = world.Client(ada);
        using var recipient = world.Client(ben);
        using var shop = world.Client(ben, site: "shop");
        var viewer = (await RequestAsync(recipient)).GetProperty("me").GetGuid();
        var room = (await RequestAsync(author, "open", [viewer])).GetProperty("id").GetGuid();
        await RequestAsync(author, "send", [viewer], room, Guid.NewGuid(), new { text = "private-note" });
        await RequestAsync(shop, "open", site: "shop");
        var data = world.First.Services.GetRequiredService<ContactData>();
        using var export = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        await data.ExportAsync("main", ben, export, Token);
        Assert.DoesNotContain("private-note", export.ToString(), StringComparison.Ordinal);
        Assert.Equal(3L, await CountAsync(world));
        await data.EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        Assert.Equal(1L, await CountAsync(world));
        Assert.Equal("other", await world.ScalarAsync("SELECT environment FROM portaqor.conversation"));
        Assert.Empty((await RequestAsync(author)).GetProperty("private").EnumerateArray());
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    public async Task Erasing_a_contact_also_ends_a_conversation_whose_key_names_them(string format)
    {
        await using var world = await StartAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        var key = $"order-{ben.ToString(format).ToUpperInvariant()}";
        await using var page = await world.OpenAsync(ada, [new { name = "order", key }]);
        await page.UntilAsync("ready");
        using var author = world.Client(ada);
        var room = (await RequestAsync(author, "open", key: key)).GetProperty("id").GetGuid();
        await RequestAsync(author, "send", id: room, request: Guid.NewGuid(), data: new { text = "temporary" }, key: key);
        Assert.Equal(2L, await CountAsync(world));
        await world.First.Services.GetRequiredService<ContactData>().EraseAsync(AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        Assert.Equal(0L, await CountAsync(world));
    }

    private static Task<object?> CountAsync(EchoWorld world) =>
        world.ScalarAsync("SELECT (SELECT count(*) FROM portaqor.conversation) + (SELECT count(*) FROM portaqor.conversation_send)");

    private static async Task<JsonElement> RequestAsync(
        HttpClient client, string action = "read", Guid[]? viewers = null, Guid? id = null, Guid? request = null, object? data = null, long? through = null,
        string scope = "order", string key = "a", int expected = 200, string site = "customers", Guid? revision = null, Guid? seenAs = null)
    {
        using var response = await client.PostAsJsonAsync($"/v1/{site}/conversation", new { scope, key, action, viewers, id, request, data, through, revision, seenAs }, Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.True((int)response.StatusCode == expected, $"{response.StatusCode} for {action}, wanted {expected}: {body}");
        return body;
    }
}
