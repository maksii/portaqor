using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Shared temporary state, also as a lock, and what a contact leaves behind.</summary>
public sealed class StateTests(EchoFixture fixture) : IClassFixture<EchoFixture>
{
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EchoWorld World => fixture.World;

    private string Announced => $$"""state {"name":"presence","scope":"topic","key":"{{_key}}"}""";

    [Fact]
    public async Task State_of_one_instance_is_read_on_another_and_each_change_is_announced_once()
    {
        await using var there = await World.OpenAsync(Guid.CreateVersion7(), [new { name = "topic", key = _key }], on: fixture.Second);
        await there.UntilAsync("ready");
        var (here, other) = (World.Call(_contact).State, World.Call(Guid.CreateVersion7(), fixture.Second).State);

        await here.SetAsync("presence", _key, "ada", new Presence("typing"), Token);
        await there.ShowsAsync(Announced);
        await here.SetAsync("presence", _key, "bram", new Presence("reading"), Token);
        var both = await other.GetAsync<Presence>("presence", _key, Token);
        // The same value again only moves the end. A page that is told would ask for nothing new.
        await here.SetAsync("presence", _key, "ada", new Presence("typing"), Token);
        await here.RemoveAsync("presence", _key, "ada", Token);
        await here.RemoveAsync("presence", _key, "ada", Token);
        await there.ShowsAsync(Announced, Announced, Announced);

        Assert.Equal(["ada typing", "bram reading"], both.Select(entry => $"{entry.Key} {entry.Value.Status}").Order());
        Assert.Equal("bram", Assert.Single(await other.GetAsync<Presence>("presence", _key, Token)).Key);
    }

    [Fact]
    public async Task State_disappears_at_its_end_and_the_page_is_told()
    {
        await using var there = await World.OpenAsync(Guid.CreateVersion7(), [new { name = "topic", key = _key }], on: fixture.Second);
        await there.UntilAsync("ready");
        await World.Call(_contact).State.SetAsync("brief", _key, "ada", new Greeting("one second"), Token);
        await there.UntilAsync("state");

        // Nobody reads it after its end, also when no sweep has run.
        await Eventually.TrueAsync(async () => (await World.Call(_contact).State.GetAsync<Greeting>("brief", _key, Token)).Count == 0, TimeSpan.FromSeconds(3));
        await World.SweepAsync();

        await there.UntilAsync(() => there.Events.Count(received => received.Event == "state") == 2, "the announcement of the end");
        Assert.Equal(0L, await World.ScalarAsync($"SELECT count(*) FROM portaqor.shared_state WHERE scope_key = '{_key}'"));
    }

    [Fact]
    public async Task Without_the_rule_of_the_scope_nobody_reads_or_sets_state()
    {
        World.Rules.Refuse(_contact, $"topic/{_key}");
        await World.System().State.SetAsync("presence", _key, "system", new Presence("here"), Token);
        var state = World.Call(_contact).State;

        foreach (var act in new Func<Task>[]
        {
            () => state.GetAsync<Presence>("presence", _key, Token),
            () => state.SetAsync("presence", _key, "ada", new Presence("x"), Token),
            () => state.TrySetAsync("presence", _key, "ada", new Presence("x"), Token),
            () => state.RemoveAsync("presence", _key, "system", Token),
            () => state.ClearAsync("presence", _key, Token),
        })
        {
            Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(act)).Code);
        }

        Assert.Equal("system", Assert.Single(await World.System().State.GetAsync<Presence>("presence", _key, Token)).Key);
    }

    [Fact]
    public async Task A_read_only_call_reads_state_and_changes_nothing()
    {
        await World.System().State.SetAsync("presence", _key, "ada", new Presence("here"), Token);
        var call = ReadOnlyCall();

        Assert.Single(await call.State.GetAsync<Presence>("presence", _key, Token));
        foreach (var act in new Func<Task>[]
        {
            () => call.Live.ChangedAsync("topic", _key, Token),
            () => call.Live.SendAsync("topic", _key, new Comment("x"), Token),
            () => call.Live.SendAsync(new LiveAudience(roles: ["Agent"]), new Greeting("x"), Token),
            () => call.Live.SendAsync("topic", _key, new LiveAudience(contacts: [_contact]), new Comment("x"), Token),
            () => call.Live.SendToContactAsync(_contact, new Greeting("x"), Token),
            () => call.State.SetAsync("presence", _key, "ada", new Presence("x"), Token),
            () => call.State.TrySetAsync("presence", _key, "ada", new Presence("x"), Token),
            () => call.State.RemoveAsync("presence", _key, "ada", Token),
            () => call.State.ClearAsync("presence", _key, Token),
        })
        {
            await Assert.ThrowsAnyAsync<Exception>(act);
        }

        Assert.Equal("here", Assert.Single(await call.State.GetAsync<Presence>("presence", _key, Token)).Value.Status);
        Assert.Equal(1L, await World.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE topic LIKE '%{_key}'"));
    }

    [Fact]
    public async Task Clearing_a_state_removes_every_entry_with_one_event_and_an_empty_one_tells_nothing()
    {
        var state = World.Call(_contact).State;
        for (var i = 0; i < 10; i++) await state.SetAsync("presence", _key, $"entry-{i}", new Presence("here"), Token);
        await state.SetAsync("brief", _key, "other-state", new Greeting("stays"), Token);
        await state.SetAsync("presence", $"{_key}-other", "other-key", new Presence("stays"), Token);
        await using var there = await World.OpenAsync(Guid.CreateVersion7(), [new { name = "topic", key = _key }], on: fixture.Second);
        // The stream can begin before the events of the entries. This one is behind them.
        await World.ChangeAsync(_key);
        await there.UntilAsync("changed");
        var before = there.Events.Count;

        await state.ClearAsync("presence", _key, Token);
        await state.ClearAsync("presence", _key, Token);
        await World.ChangeAsync(_key);

        await there.UntilAsync(() => there.Events.Count(received => received.Event == "changed") == 2, "the marker");
        Assert.Equal([Announced, $$"""changed {"scope":"topic","key":"{{_key}}"}"""], there.Events.Skip(before).Select(received => received.ToString()));
        Assert.Empty(await state.GetAsync<Presence>("presence", _key, Token));
        Assert.Single(await state.GetAsync<Greeting>("brief", _key, Token));
        Assert.Single(await state.GetAsync<Presence>("presence", $"{_key}-other", Token));
    }

    [Fact]
    public async Task Of_two_simultaneous_claims_exactly_one_wins()
    {
        const int Rounds = 1000;
        var (ada, bram) = (World.Call(_contact).State, World.Call(Guid.CreateVersion7(), fixture.Second).State);
        var wins = (Ada: 0, Bram: 0);
        await Parallel.ForEachAsync(Enumerable.Range(0, Rounds), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token }, async (round, token) =>
        {
            var key = $"{_key}-{round}";
            using var start = new Barrier(2);
            var results = await Task.WhenAll(Claim(ada, "ada"), Claim(bram, "bram"));
            Assert.True(results[0] ^ results[1], $"Round {round}: {results[0]} and {results[1]}");
            var owner = Assert.Single(await World.System().State.GetAsync<Presence>("presence", key, token)).Value.Status;
            Assert.Equal(results[0] ? "ada" : "bram", owner);
            if (results[0]) Interlocked.Increment(ref wins.Ada);
            else Interlocked.Increment(ref wins.Bram);

            Task<bool> Claim(ISharedState state, string who) => Task.Run(() =>
            {
                start.SignalAndWait(token);
                return state.TrySetAsync("presence", key, "lock", new Presence(who), token);
            }, token);
        });

        // Otherwise the two did not meet at all.
        Assert.True(wins.Ada > 20 && wins.Bram > 20, $"{wins}");
    }

    [Fact]
    public async Task A_lock_belongs_to_its_owner_until_it_ends_or_is_removed()
    {
        var (ada, bram) = (World.Call(_contact).State, World.Call(Guid.CreateVersion7(), fixture.Second).State);
        Assert.True(await ada.TrySetAsync("brief", _key, "lock", new Greeting("ada"), Token));
        // It ends by itself, also before any sweep.
        await Eventually.TrueAsync(() => bram.TrySetAsync("brief", _key, "lock", new Greeting("bram"), Token), TimeSpan.FromSeconds(4));

        // Check ownership on a longer lease. A busy runner can pause between calls for longer than "brief".
        Assert.True(await ada.TrySetAsync("presence", _key, "lock", new Presence("ada"), Token));
        Assert.False(await bram.TrySetAsync("presence", _key, "lock", new Presence("bram"), Token));
        Assert.True(await ada.TrySetAsync("presence", _key, "lock", new Presence("ada again"), Token));
        Assert.Equal("ada again", Assert.Single(await bram.GetAsync<Presence>("presence", _key, Token)).Value.Status);
        // The claim itself ends it: no sweep comes between the end of the time and the next claim.
        await World.ExecuteAsync("UPDATE portaqor.shared_state SET expires_at = now() - interval '1 second' WHERE name = 'presence' AND scope_key LIKE '%' || $1",
            new NpgsqlParameter<string> { TypedValue = _key });
        Assert.True(await bram.TrySetAsync("presence", _key, "lock", new Presence("bram"), Token));
        Assert.False(await ada.TrySetAsync("presence", _key, "lock", new Presence("ada"), Token));
        await bram.RemoveAsync("presence", _key, "lock", Token);
        Assert.True(await ada.TrySetAsync("presence", _key, "lock", new Presence("ada"), Token));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Waiting_for_the_previous_writer_does_not_consume_the_renewed_lease(bool conditional, bool delete)
    {
        var state = World.System("customers", "partners").State;
        await state.SetAsync("presence", _key, "lock", new Presence("here"), Token);
        await using var connection = await World.First.Services.GetRequiredService<IDatabase>().Source.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        const string Target = "portaqor.shared_state WHERE name = 'presence' AND site = 'partners' AND scope_key LIKE '%' || $1";
        await using var hold = new NpgsqlCommand(delete ? $"DELETE FROM {Target} RETURNING 1" : $"SELECT 1 FROM {Target} FOR UPDATE", connection, transaction);
        hold.Parameters.Add(new NpgsqlParameter<string> { TypedValue = _key });
        Assert.Equal(1, await hold.ExecuteScalarAsync(Token));
        var renewal = RenewAsync();
        await Eventually.TrueAsync(async () => await World.ScalarAsync("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid)))
            """, new NpgsqlParameter<int> { TypedValue = connection.ProcessID }) is true);
        // Hold the final site beyond the short interval ignored by the normal heartbeat path.
        await World.ExecuteAsync("SELECT pg_sleep(0.03)");
        var earliestExpiry = Assert.IsType<DateTime>(await World.ScalarAsync("SELECT clock_timestamp() + interval '30 seconds'"));
        await transaction.CommitAsync(Token);
        await renewal;
        var expiries = Assert.IsType<DateTime[]>(await World.ScalarAsync(
            "SELECT array_agg(expires_at) FROM portaqor.shared_state WHERE name = 'presence' AND scope_key LIKE '%' || $1",
            new NpgsqlParameter<string> { TypedValue = _key }));
        Assert.Equal(2, expiries.Length);
        Assert.All(expiries, expiry => Assert.True(expiry >= earliestExpiry));

        async Task RenewAsync()
        {
            if (conditional) Assert.True(await state.TrySetAsync("presence", _key, "lock", new Presence("here"), Token));
            else await state.SetAsync("presence", _key, "lock", new Presence("here"), Token);
        }
    }

    [Fact]
    public async Task A_shared_scope_has_one_state_for_all_its_sites()
    {
        var other = Guid.CreateVersion7();
        Assert.True(await World.Call(_contact).State.TrySetAsync("lock", _key, "form", new Presence("customers"), Token));
        Assert.False(await World.Call(other, fixture.Second, "partners").State.TrySetAsync("lock", _key, "form", new Presence("partners"), Token));

        Assert.Equal("customers", Assert.Single(await World.Call(other, site: "partners").State.GetAsync<Presence>("lock", _key, Token)).Value.Status);
        Assert.Single(await World.System("customers", "partners").State.GetAsync<Presence>("lock", _key, Token));
    }

    [Fact]
    public async Task State_of_another_site_or_environment_is_not_seen()
    {
        await World.Call(_contact).State.SetAsync("presence", _key, "ada", new Presence("customers"), Token);

        Assert.Empty(await World.Call(_contact, site: "partners").State.GetAsync<Presence>("presence", _key, Token));
        Assert.Empty(await World.Call(_contact, site: "shop").State.GetAsync<Presence>("presence", _key, Token));
        Assert.True(await World.Call(_contact, site: "partners").State.TrySetAsync("presence", _key, "ada", new Presence("partners"), Token));
    }

    [Fact]
    public async Task State_can_be_set_together_with_other_work_or_not_at_all()
    {
        var call = World.Call(_contact);
        var units = World.First.Services.GetRequiredService<WorkUnits>();
        var failing = units.Begin();
        await call.InUnitOfWorkAsync(failing, async () =>
        {
            await call.State.SetAsync("presence", _key, "ada", new Presence("never"), Token);
            return 0;
        });
        failing.Add(WorkPhase.Write, "SELECT portaqor.require(false, 'PQ004')", []);
        await Assert.ThrowsAsync<PortaqorException>(() => failing.CommitAsync(Token));

        Assert.Empty(await call.State.GetAsync<Presence>("presence", _key, Token));
        Assert.Equal(0L, await World.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE topic LIKE '%{_key}'"));
    }

    [Fact]
    public async Task Clearing_a_state_is_stored_with_other_work_or_not_at_all()
    {
        var call = World.Call(_contact);
        for (var i = 0; i < 3; i++) await call.State.SetAsync("presence", _key, $"entry-{i}", new Presence("here"), Token);
        var units = World.First.Services.GetRequiredService<WorkUnits>();
        var (failing, working) = (units.Begin(), units.Begin());
        foreach (var work in new[] { failing, working })
        {
            await call.InUnitOfWorkAsync(work, async () =>
            {
                await call.State.ClearAsync("presence", _key, Token);
                return 0;
            });
        }

        failing.Add(WorkPhase.Write, "SELECT portaqor.require(false, 'PQ004')", []);
        await Assert.ThrowsAsync<PortaqorException>(() => failing.CommitAsync(Token));
        Assert.Equal(3, (await call.State.GetAsync<Presence>("presence", _key, Token)).Count);
        Assert.Equal(3L, await EventsAsync());

        await working.CommitAsync(Token);
        Assert.Empty(await call.State.GetAsync<Presence>("presence", _key, Token));
        Assert.Equal(4L, await EventsAsync());

        Task<object?> EventsAsync() => World.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE topic LIKE '%{_key}'");
    }

    [Theory]
    [InlineData("unknown", "topic key")]
    [InlineData("presence", "wrong key")]
    public async Task Unknown_names_and_malformed_keys_are_refused(string name, string kind)
    {
        var key = kind == "wrong key" ? "a/b" : _key;
        await Assert.ThrowsAnyAsync<Exception>(() => World.System().State.SetAsync(name, key, "ada", new Presence("x"), Token));
        await Assert.ThrowsAnyAsync<Exception>(() => World.System().State.SetAsync("presence", _key, "a/b", new Presence("x"), Token));
        await Assert.ThrowsAnyAsync<Exception>(() => World.System().Live.ChangedAsync(name, key, Token));
        Assert.Equal(0L, await World.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE topic LIKE '%{_key}'"));
    }

    [Fact]
    public async Task Too_much_content_is_refused()
    {
        var text = new string('x', 70_000);
        await Assert.ThrowsAsync<InvalidOperationException>(() => World.System().Live.SendAsync("topic", _key, new Comment(text), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => World.System().State.SetAsync("presence", _key, "ada", new Presence(text), Token));
        Assert.Equal(0L, await World.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE topic LIKE '%{_key}'"));
    }

    private CallState ReadOnlyCall()
    {
        var call = World.Call(_contact);
        return World.First.Services.GetRequiredService<CallFactory>().Create(new CallStart
        {
            Kind = CallKind.Operation, Name = "operation test", Site = call.Site, Originator = call.Originator, Reference = "TEST-TEST", Services = World.First.Services, ReadOnly = true,
        });
    }
}
