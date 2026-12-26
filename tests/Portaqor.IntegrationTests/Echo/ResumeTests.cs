using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>A page that comes back gets what it missed, or is told that it has to read its state.</summary>
public sealed class ResumeTests(EchoFixture fixture, PostgresFixture postgres) : IClassFixture<EchoFixture>
{
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EchoWorld World => fixture.World;

    private object[] Scopes => [new { name = "topic", key = _key }];

    private string Topic => $"main/customers/scope/topic/{_key}";

    [Fact]
    public async Task Events_between_two_streams_arrive_on_the_next_one_on_another_instance()
    {
        string position;
        await using (var first = await World.OpenAsync(_contact, Scopes))
        {
            await first.UntilAsync("ready");
            await World.ChangeAsync(_key);
            await first.UntilAsync("changed");
            position = first.Position!;
        }

        await SendAsync("one", "two");
        await World.Call(_contact).Live.SendToContactAsync(_contact, new Greeting("hello"), Token);
        await World.ChangeAsync("somebody-else");
        await Eventually.TrueAsync(async () => await UnreadAsync(fixture.Second) == 0);

        await using var second = await World.OpenAsync(_contact, Scopes, after: position, on: fixture.Second);
        await second.UntilAsync(() => second.Events.Count == 5, "the missed events");
        Assert.Equal(["ready", "message", "message", "message", "ready"], second.Events.Select(received => received.Event));
        // Until the missed events are there, the page must keep its old position. Then it moves on, also on quiet topics.
        Assert.Equal(position, second.Events[0].Id);
        Assert.Equal(["one", "two", "hello"], second.Events.Skip(1).Take(3).Select(received => System.Text.Json.JsonElement.Parse(received.Data).GetProperty("data").GetProperty("text").GetString()));
        Assert.NotEqual(second.Events[3].Id, second.Events[4].Id);

        await SendAsync("live");
        await second.UntilAsync(() => second.Events.Count == 6, "the next event");
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("{mark}")]
    [InlineData("{mark}.1")]
    [InlineData("{mark}.-1.0")]
    [InlineData("{mark}. 1.0")]
    [InlineData("{mark}.1.0.0")]
    [InlineData("00000000.1.0")]
    [InlineData("{MARK}.1.0")]
    [InlineData("{mark}.99999999999999999999999.0")]
    [InlineData("{mark}.18446744073709551615.0")]
    [InlineData("{mark}.9000000000000000000.9223372036854775807")]
    public async Task A_position_that_was_never_given_out_gets_reset_and_the_stream_goes_on(string after)
    {
        var mark = State(World.First).Mark;
        after = after.Replace("{mark}", mark, StringComparison.Ordinal).Replace("{MARK}", mark.ToUpperInvariant() + "x", StringComparison.Ordinal);

        await using var stream = await World.OpenAsync(_contact, Scopes, after: after);
        await stream.UntilAsync("reset");
        await World.ChangeAsync(_key);
        await stream.UntilAsync("changed");

        Assert.Equal(["ready", "reset", "changed"], stream.Events.Select(received => received.Event));
        Assert.Equal("""{"reason":"position"}""", stream.Events[1].Data);
        // The page goes on from here and never again from its bad position.
        Assert.True(EventPosition.TryRead(stream.Events[1].Id, mark, out _));
        var (status, body) = await World.AskAsync(_contact, Scopes, after: after);
        Assert.Equal((200, "position"), (status, body.GetProperty("reset").GetString()));
        Assert.Equal(0, body.GetProperty("events").GetArrayLength());
        Assert.True(EventPosition.TryRead(body.GetProperty("position").GetString(), mark, out _));
    }

    [Fact]
    public async Task A_position_from_before_the_retention_gets_reset_and_a_younger_one_does_not()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        await InsertAsync(world, "11 minutes", 1);
        var old = await PositionAsync(world);
        await InsertAsync(world, "601 seconds", 2);
        await InsertAsync(world, "595 seconds", 3);
        var young = await PositionAsync(world);
        await InsertAsync(world, "1 second", 4);
        // The instance must have read the last event. Otherwise it is a new one for the page and not a missed one.
        await PositionAsync(world);

        await world.SweepAsync();

        Assert.Equal(2L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event"));
        await using var tooOld = await world.OpenAsync(_contact, Scopes, after: old);
        await using var justRight = await world.OpenAsync(_contact, Scopes, after: young);
        await tooOld.UntilAsync("reset");
        await justRight.UntilAsync(() => justRight.Events.Count == 3, "the missed event");
        Assert.Equal(["ready", "reset"], tooOld.Events.Select(received => received.Event));
        Assert.Equal(["ready", "message", "ready"], justRight.Events.Select(received => received.Event));
        Assert.Equal("position", (await world.AskAsync(_contact, Scopes, after: old)).Body.GetProperty("reset").GetString());
    }

    [Theory]
    [InlineData(EventStore.Most, false)]
    [InlineData(EventStore.Most + 1, true)]
    public async Task Up_to_a_thousand_missed_events_are_sent(int count, bool isReset)
    {
        string position;
        await using (var first = await World.OpenAsync(_contact, Scopes))
        {
            await first.UntilAsync("ready");
            position = first.Position!;
        }

        await World.ExecuteAsync(
            "INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload) SELECT 'main', 'customers', $1, 'changed', 'topic', NULL FROM generate_series(1, $2)",
            new NpgsqlParameter<string> { TypedValue = Topic }, new NpgsqlParameter<int> { TypedValue = count });
        await Eventually.TrueAsync(async () => await UnreadAsync(World.First) == 0);

        await using var second = await World.OpenAsync(_contact, Scopes, after: position);
        if (isReset)
        {
            await second.UntilAsync("reset");
            Assert.Equal(2, second.Events.Count);
        }
        else
        {
            await second.UntilAsync(() => second.Events.Count == count + 2, "every missed event");
            Assert.Equal(count, second.Events.Select(received => received.Id).Skip(1).SkipLast(1).Distinct().Count());
        }
    }

    [Fact]
    public async Task Asking_with_json_gives_the_same_events_order_and_positions_as_the_stream()
    {
        await using var stream = await World.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        var (status, first) = await World.AskAsync(_contact, Scopes, on: fixture.Second);
        Assert.Equal(200, status);
        Assert.Equal(["events", "position", "reset", "refused"], first.EnumerateObject().Select(member => member.Name));
        Assert.Equal((0, "null", 0), (first.GetProperty("events").GetArrayLength(), first.GetProperty("reset").GetRawText(), first.GetProperty("refused").GetArrayLength()));

        await World.ChangeAsync(_key);
        await SendAsync("Zoë \"quoted\"");
        await World.Call(_contact).State.SetAsync("presence", _key, "ada", new Presence("here"), Token);
        await stream.UntilAsync(() => stream.Events.Count == 4, "three events");
        await Eventually.TrueAsync(async () => await UnreadAsync(fixture.Second) == 0);

        var (_, second) = await World.AskAsync(_contact, Scopes, after: first.GetProperty("position").GetString(), on: fixture.Second);
        Assert.Equal(
            stream.Events.Skip(1),
            second.GetProperty("events").EnumerateArray().Select(item => new PageEventText(item.GetProperty("id").GetString(), item.GetProperty("event").GetString()!, item.GetProperty("data").GetRawText())));
        var position = second.GetProperty("position").GetString();
        Assert.Equal(0, (await World.AskAsync(_contact, Scopes, after: position)).Body.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task A_position_that_another_instance_gave_out_a_moment_ago_is_kept()
    {
        // A database of its own: an event of another test would move the instance past the position.
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var (mark, position, _) = State(world.First);
        // One transaction further than this instance has read, but not further than the server.
        await world.ExecuteAsync("SELECT pg_current_xact_id()");
        var ahead = new EventPosition(position.Transaction + 1, 5).ToText(mark);

        var (_, body) = await world.AskAsync(_contact, Scopes, after: ahead);

        Assert.Equal(ahead, body.GetProperty("position").GetString());
        Assert.Equal("null", body.GetProperty("reset").GetRawText());
    }

    [Fact]
    public async Task After_a_restore_every_page_reads_its_state_again_and_both_instances_agree()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var second = await world.AddInstanceAsync();
        await using var here = await world.OpenAsync(_contact, Scopes);
        await using var there = await world.OpenAsync(_contact, Scopes, on: second);
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");
        var old = State(world.First);

        // Rows of another server have transaction numbers that this one has not reached.
        await world.ExecuteAsync(
            """
            INSERT INTO portaqor.event (tx, environment, site, topic, kind, subject)
            VALUES (((pg_current_xact_id()::text)::bigint + 1000000)::text::xid8, 'main', 'customers', 'main/customers/scope/topic/x', 'changed', 'topic')
            """);

        // One of them notices it and begins the new history. The other one learns it with its next question.
        foreach (var page in new[] { here, there }) await page.UntilAsync("reset", TimeSpan.FromSeconds(4));
        Assert.Equal(State(world.First).Mark, State(second).Mark);
        Assert.NotEqual(old.Mark, State(world.First).Mark);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event"));
        await world.ChangeAsync(_key);
        foreach (var page in new[] { here, there })
        {
            await page.UntilAsync("changed");
            Assert.Equal(["ready", "reset", "changed"], page.Events.Select(received => received.Event));
            Assert.StartsWith(State(world.First).Mark, page.Events[1].Id, StringComparison.Ordinal);
        }

        await using var again = await world.OpenAsync(_contact, Scopes, after: old.Position.ToText(old.Mark));
        await again.UntilAsync("reset");
    }

    private static EventState State(Product instance) => instance.Services.GetRequiredService<LiveStreams>().State!;

    /// <summary>Messages of one unit of work.</summary>
    private async Task SendAsync(params string[] texts)
    {
        var work = World.First.Services.GetRequiredService<WorkUnits>().Begin();
        var call = World.Call(_contact);
        await call.InUnitOfWorkAsync(work, async () =>
        {
            foreach (var text in texts) await call.Live.SendAsync("topic", _key, new Comment(text), Token);
            return 0;
        });
        await work.CommitAsync(Token);
    }

    /// <summary>Events that an instance has not read yet.</summary>
    private async Task<long> UnreadAsync(Product instance)
    {
        var (_, position, _) = State(instance);
        return (long)(await World.ScalarAsync(
            "SELECT count(*) FROM portaqor.event WHERE (tx, seq) > ($1, $2)",
            new NpgsqlParameter<ulong> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Xid8, TypedValue = position.Transaction }, new NpgsqlParameter<long> { TypedValue = position.Number }))!;
    }

    private Task InsertAsync(EchoWorld world, string age, int number) => world.ExecuteAsync(
        "INSERT INTO portaqor.event (created_at, environment, site, topic, kind, subject, payload) VALUES (now() - $2::text::interval, 'main', 'customers', $1, 'message', 'comment.added', jsonb_build_object('number', $3))",
        new NpgsqlParameter<string> { TypedValue = Topic }, new NpgsqlParameter<string> { TypedValue = age }, new NpgsqlParameter<int> { TypedValue = number });

    private static async Task<string> PositionAsync(EchoWorld world)
    {
        await Eventually.TrueAsync(async () => (long)(await world.ScalarAsync(
            "SELECT count(*) FROM portaqor.event WHERE (tx, seq) > ($1, $2)",
            new NpgsqlParameter<ulong> { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Xid8, TypedValue = State(world.First).Position.Transaction },
            new NpgsqlParameter<long> { TypedValue = State(world.First).Position.Number }))! == 0);
        return State(world.First).Position.ToText(State(world.First).Mark);
    }
}
