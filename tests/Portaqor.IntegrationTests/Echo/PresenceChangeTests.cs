using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>What pages hear of contacts who come and go. The classes run side by side, because most of their time is waiting for silence.</summary>
public abstract class PresenceChanges(PostgresFixture postgres)
{
    private protected static CancellationToken Token => TestContext.Current.CancellationToken;

    private protected const string Joined = """presence {"scope":"desk","key":"a"}""";

    private protected static object Form(string key) => new { name = "form", key };

    private protected static object Desk(string key = "a", string name = "desk") => new { name, key };

    private protected Task<EchoWorld> AnnouncingAsync(Dictionary<string, string?>? settings = null) => EchoWorld.StartAsync(postgres, settings, register: p =>
    {
        p.Scope("desk").WithoutRecord("A desk that tells who comes and goes.").Allow(Rule.SignedIn()).TrackPresence(announceChanges: true);
        p.Scope("hall").WithoutRecord("The same for two sites.").Allow(Rule.SignedIn()).OnSites("customers").SharedWith("partners").TrackPresence(announceChanges: true);
    });

    private protected static Task<object?> EventsAsync(EchoWorld world) => world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence'");

    private protected static int Told(PageStream stream) => stream.Events.Count(received => received.Event == "presence");

    /// <summary>Until nothing is waiting any more: the wait of a closed tab, the sweep and the delivery.</summary>
    private protected static Task SettleAsync() => Task.Delay(TimeSpan.FromSeconds(2.5), Token);
}

/// <summary>Pages that open and close.</summary>
public sealed class PresenceChangeTests(PostgresFixture postgres) : PresenceChanges(postgres)
{
    [Fact]
    public async Task The_first_and_the_last_page_of_a_contact_are_announced_once_on_every_instance_and_nothing_between()
    {
        await using var world = await AnnouncingAsync();
        var second = await world.AddInstanceAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var here = await world.OpenAsync(ada, [Desk(), Form("a")]);
        await using var there = await world.OpenAsync(Guid.NewGuid(), [Desk()], on: second);
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");
        await SettleAsync();
        var (before, beforeThere) = (Told(here), Told(there));
        var position = here.Position;

        var first = await world.OpenAsync(ben, [Desk(), Form("a")], on: second);
        await here.UntilAsync(() => Told(here) == before + 1, "the arrival", TimeSpan.FromSeconds(2));
        await there.UntilAsync(() => Told(there) == beforeThere + 1, "the arrival", TimeSpan.FromSeconds(2));
        Assert.Equal(3, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        // Another tab, on the other instance, and the end of one of the two.
        var tab = await world.OpenAsync(ben, [Desk()]);
        await tab.UntilAsync("ready");
        await first.DisposeAsync();
        await SettleAsync();
        Assert.Equal((before + 1, beforeThere + 1), (Told(here), Told(there)));

        await tab.DisposeAsync();
        await here.UntilAsync(() => Told(here) == before + 2, "the departure", TimeSpan.FromSeconds(2));
        await there.UntilAsync(() => Told(there) == beforeThere + 2, "the departure", TimeSpan.FromSeconds(2));
        Assert.Equal(2, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        await SettleAsync();
        Assert.Equal(before + 2, Told(here));

        Assert.All(here.Events.Where(received => received.Event == "presence"), received => Assert.Equal(Joined, received.ToString()));
        Assert.DoesNotContain(ben.ToString("D"), here.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence' AND (contact_id IS NOT NULL OR payload IS NOT NULL OR topic NOT LIKE '%/desk/%')"));
        // A page that polls, or comes back with its position, hears the same.
        var (_, body) = await world.AskAsync(ada, [Desk()], after: position);
        Assert.Equal(2, body.GetProperty("events").EnumerateArray().Count(item => item.GetProperty("event").GetString() == "presence"));
    }

    /// <summary>During an upgrade. The older instance stores and removes leases, and it writes no event.</summary>
    [Fact]
    public async Task An_updated_instance_announces_who_comes_and_goes_on_an_older_one()
    {
        await using var world = await AnnouncingAsync();
        var older = Guid.NewGuid();
        await world.ScalarAsync("INSERT INTO portaqor.instance (id, name, version, roles) VALUES ($1, 'old', '1.1.1', '{Api,Worker}') RETURNING 1", new NpgsqlParameter { Value = older });
        // It reads the rows of the others when it starts.
        var updated = await world.AddInstanceAsync();
        await Eventually.TrueAsync(() => updated.Services.GetRequiredService<IInstance>().SilentScopes.Order().SequenceEqual(["desk", "hall"]));
        await using var page = await world.OpenAsync(Guid.NewGuid(), [Desk()], on: updated);
        await page.UntilAsync("ready");
        await SettleAsync();
        var before = Told(page);

        await world.ScalarAsync(
            """
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            SELECT environment, site, scope, scope_key, $1, $2, now() + interval '1 minute' FROM portaqor.live_presence WHERE scope = 'desk' LIMIT 1 RETURNING 1
            """,
            new NpgsqlParameter { Value = Guid.NewGuid() }, new NpgsqlParameter { Value = older });
        await page.UntilAsync(() => Told(page) == before + 1, "the arrival", TimeSpan.FromSeconds(5));
        await SettleAsync();
        Assert.Equal(before + 1, Told(page));
        Assert.Equal(Joined, page.Events.Last(received => received.Event == "presence").ToString());

        await world.ScalarAsync("DELETE FROM portaqor.live_presence WHERE instance_id = $1 RETURNING 1", new NpgsqlParameter { Value = older });
        await page.UntilAsync(() => Told(page) == before + 2, "the departure", TimeSpan.FromSeconds(5));
        await SettleAsync();
        Assert.Equal(before + 2, Told(page));
    }

    [Fact]
    public async Task A_closed_page_that_follows_again_at_once_is_not_announced()
    {
        await using var world = await AnnouncingAsync();
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), [Desk()]);
        var ben = Guid.NewGuid();
        var stream = await world.OpenAsync(ben, [Desk()]);
        await stream.UntilAsync("ready");
        await SettleAsync();
        var before = Told(watcher);
        for (var i = 0; i < 3; i++)
        {
            await stream.DisposeAsync();
            // The third time the connection was lost, and the page takes most of a second.
            await Task.Delay(i < 2 ? 100 : 800, Token);
            stream = await world.OpenAsync(ben, [Desk(), Desk($"other-{i}")]);
            await stream.UntilAsync("ready");
        }

        await SettleAsync();
        Assert.Equal(before, Told(watcher));
        await stream.DisposeAsync();
    }

    [Fact]
    public async Task A_shared_scope_announces_only_to_the_site_whose_count_changed_and_other_scopes_stay_silent()
    {
        await using var world = await AnnouncingAsync();
        await using var customers = await world.OpenAsync(Guid.NewGuid(), [Desk(name: "hall"), Desk(name: "form"), Desk(name: "page")]);
        await using var partners = await world.OpenAsync(Guid.NewGuid(), [Desk(name: "hall")], site: "partners");
        await customers.UntilAsync("ready");
        await partners.UntilAsync("ready");
        await SettleAsync();
        var (before, other) = (Told(customers), Told(partners));

        await using (var visitor = await world.OpenAsync(Guid.NewGuid(), [Desk(name: "hall"), Desk(name: "form"), Desk(name: "page")]))
            await customers.UntilAsync(() => Told(customers) == before + 1, "the arrival");
        await customers.UntilAsync(() => Told(customers) == before + 2, "the departure");
        await SettleAsync();

        Assert.Equal((before + 2, other), (Told(customers), Told(partners)));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.event WHERE kind = 'presence' AND subject <> 'hall'"));
    }
}

/// <summary>Streams that end and begin again without anybody leaving.</summary>
public sealed class PresenceRotationTests(PostgresFixture postgres) : PresenceChanges(postgres)
{
    [Fact]
    public async Task The_planned_end_of_a_stream_and_a_change_of_topics_are_no_departure()
    {
        await using var world = await AnnouncingAsync(new() { ["Portaqor:Live:StreamDuration"] = "00:00:02" });
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        using var stop = new CancellationTokenSource();
        var pages = new[] { ada, ben }.Select(contact => FollowAsync(contact)).ToArray();
        await Eventually.PassesAsync(async () => Assert.Equal(2, await world.System().Live.Presence.CountAsync("desk", "a", Token)));
        await SettleAsync();
        var before = await EventsAsync(world);

        for (var i = 0; i < 40; i++)
        {
            // Whoever reads in the gap must not see a count that no event corrects.
            Assert.Equal(2, await world.System().Live.Presence.CountAsync("desk", "a", Token));
            await Task.Delay(200, Token);
        }

        Assert.Equal(before, await EventsAsync(world));
        await stop.CancelAsync();
        Assert.All(await Task.WhenAll(pages), rounds => Assert.True(rounds >= 3, $"{rounds} streams"));

        // As the client: it opens the next stream up to a second after the end.
        async Task<int> FollowAsync(Guid contact)
        {
            for (var rounds = 0; ; rounds++)
            {
                await using var stream = await world.OpenAsync(contact, [Desk()]);
                while (!stream.HasEnded && !stop.IsCancellationRequested) await Task.Delay(20, Token);
                if (stop.IsCancellationRequested) return rounds;
                await Task.Delay(900, Token);
            }
        }
    }

    [Fact]
    public async Task Many_contacts_at_once_are_a_few_events_and_a_refused_one_leaves_at_once()
    {
        await using var world = await AnnouncingAsync();
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), [Desk()]);
        await watcher.UntilAsync("ready");
        await SettleAsync();
        var before = Told(watcher);
        var contacts = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToArray();
        var streams = await Task.WhenAll(contacts.Select(contact => world.OpenAsync(contact, [Desk()])));
        await Eventually.PassesAsync(async () => Assert.Equal(61, await world.System().Live.Presence.CountAsync("desk", "a", Token)));
        await SettleAsync();
        Assert.InRange(Told(watcher) - before, 1, 12);

        var arrived = Told(watcher);
        foreach (var stream in streams) await stream.DisposeAsync();
        await SettleAsync();
        Assert.InRange(Told(watcher) - arrived, 1, 12);
        Assert.Equal(1, await world.System().Live.Presence.CountAsync("desk", "a", Token));

        // Polling: a refusal ends the lease without a wait.
        await world.AskAsync(contacts[0], [Desk()], polling: true);
        Assert.Equal(2, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        await SettleAsync();
        arrived = Told(watcher);
        world.Rules.Refuse(contacts[0], "desk/a");
        await world.AskAsync(contacts[0], [Desk()], polling: true);
        await watcher.UntilAsync(() => Told(watcher) == arrived + 1, "the refusal", TimeSpan.FromSeconds(2));
        Assert.Contains(world.First.Services.GetServices<IRetentionTask>(), task => task is PresenceSweep);
    }
}

/// <summary>Checks and refusals that say nothing about whether somebody is there.</summary>
public sealed class PresenceCheckTests(PostgresFixture postgres) : PresenceChanges(postgres)
{
    [Fact]
    public async Task A_check_that_is_answered_slowly_is_no_departure()
    {
        await using var world = await AnnouncingAsync();
        await using var ben = await world.OpenAsync(Guid.NewGuid(), [Desk()]);
        await ben.UntilAsync("ready");
        // The first check of a receiver falls at a random moment. The next one follows about 25 seconds later.
        await NextCheckAsync();
        await SettleAsync();
        var before = await EventsAsync(world);
        var gate = new TaskCompletionSource();
        world.Rules.Gate = gate.Task;
        await NextCheckAsync();
        await Task.Delay(TimeSpan.FromSeconds(5.5), Token);
        gate.SetResult();
        await SettleAsync();
        Assert.Equal(before, await EventsAsync(world));
        Assert.Equal(1, await world.System().Live.Presence.CountAsync("desk", "a", Token));

        async Task NextCheckAsync()
        {
            var asked = world.Rules.Questions.Count;
            await Eventually.TrueAsync(() => Task.FromResult(world.Rules.Questions.Count > asked), TimeSpan.FromSeconds(40));
        }
    }

    [Fact]
    public async Task Losing_one_topic_is_a_departure_from_that_topic_only()
    {
        await using var world = await AnnouncingAsync();
        var ben = Guid.NewGuid();
        var stream = await world.OpenAsync(ben, [Desk("a"), Desk("b")]);
        await stream.UntilAsync("ready");
        await SettleAsync();
        var before = (await CountAsync("a"), await CountAsync("b"));

        world.Rules.Refuse(ben, "desk/b");
        await stream.UntilAsync(() => stream.HasEnded, "the end", TimeSpan.FromSeconds(40));
        await stream.DisposeAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(0, await world.System().Live.Presence.CountAsync("desk", "b", Token)));
        // The client waits up to 5 seconds after such an end.
        await Task.Delay(TimeSpan.FromSeconds(4.5), Token);
        Assert.Equal(1, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        await using var again = await world.OpenAsync(ben, [Desk("a")]);
        await again.UntilAsync("ready");
        await SettleAsync();

        Assert.Equal((before.Item1, before.Item2 + 1), (await CountAsync("a"), await CountAsync("b")));

        async Task<long> CountAsync(string key) => (long)(await world.ScalarAsync($"SELECT count(*) FROM portaqor.event WHERE kind = 'presence' AND topic LIKE '%/desk/{key}'"))!;
    }

    /// <summary>Two instances that write at once would each see the lease of the other, and nobody would announce the end of the last one.</summary>
    [Fact]
    public async Task Arrivals_and_departures_of_all_instances_wait_for_each_other_and_an_erased_contact_leaves()
    {
        await using var world = await AnnouncingAsync();
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        await using var watcher = await world.OpenAsync(ada, [Desk()]);
        await watcher.UntilAsync("ready");
        await SettleAsync();
        var before = Told(watcher);

        await using (var connection = await world.First.Services.GetRequiredService<IDatabase>().OpenAsync(Token))
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            await using (var held = new Npgsql.NpgsqlCommand(PresenceWriter.LockStatement, connection, transaction)) await held.ExecuteNonQueryAsync(Token);
            await using var arriving = await world.OpenAsync(ben, [Desk()]);
            await Task.Delay(1500, Token);
            Assert.Equal(1, await world.System().Live.Presence.CountAsync("desk", "a", Token));
            await transaction.RollbackAsync(Token);
            await watcher.UntilAsync(() => Told(watcher) == before + 1, "the arrival");
        }

        await watcher.UntilAsync(() => Told(watcher) == before + 2, "the departure");
        await using var page = await world.OpenAsync(ben, [Desk()]);
        await watcher.UntilAsync(() => Told(watcher) == before + 3, "the second arrival");
        await world.First.Services.GetRequiredService<ContactData>().EraseAsync(global::Portaqor.Vestige.AuditEntry.ForCommand("main", null, "contact.erase"), ben, _ => { }, Token);
        await watcher.UntilAsync(() => Told(watcher) == before + 4, "the erased contact");
        Assert.Equal(1, await world.System().Live.Presence.CountAsync("desk", "a", Token));
    }
}

/// <summary>Instances that stop or vanish.</summary>
public sealed class PresenceInstanceTests(PostgresFixture postgres) : PresenceChanges(postgres)
{
    [Fact]
    public async Task Contacts_of_an_instance_that_is_gone_are_announced_when_their_leases_end()
    {
        await using var world = await AnnouncingAsync();
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), [Desk()]);
        await watcher.UntilAsync("ready");
        await SettleAsync();
        // A lease ends 32.5 seconds after the last check, and the sweep adds one or two: 35 seconds are enough.
        Assert.True(Assert.IsType<bool>(await world.ScalarAsync("SELECT bool_and(expires_at <= now() + interval '32.5 seconds') FROM portaqor.live_presence")));
        var before = Told(watcher);
        await world.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            SELECT 'main', 'customers', scope, 'a', gen_random_uuid(), '00000000-0000-4000-8000-000000000001', now() + interval '1 second'
              FROM unnest(ARRAY['desk', 'desk', 'form']) scope
            """);

        await watcher.UntilAsync(() => Told(watcher) > before, "the end of the leases", TimeSpan.FromSeconds(4));
        await SettleAsync();
        // Two contacts left the key at the same moment. The lease of the silent scope waits for the ordinary clean-up.
        Assert.Equal(before + 1, Told(watcher));
        Assert.Equal(1L, await world.ScalarAsync("SELECT count(*) FROM portaqor.live_presence WHERE instance_id = '00000000-0000-4000-8000-000000000001'"));
    }

    [Fact]
    public async Task An_instance_that_stops_leaves_its_contacts_time_to_move()
    {
        await using var world = await AnnouncingAsync();
        var second = await world.AddInstanceAsync();
        var (moves, leaves) = (Guid.NewGuid(), Guid.NewGuid());
        await using var watcher = await world.OpenAsync(Guid.NewGuid(), [Desk()]);
        var streams = new[] { await world.OpenAsync(moves, [Desk()], on: second), await world.OpenAsync(leaves, [Desk()], on: second) };
        foreach (var stream in streams) await stream.UntilAsync("ready");
        await SettleAsync();
        var before = Told(watcher);

        await second.StopAsync();
        foreach (var stream in streams) await stream.DisposeAsync();
        await Task.Delay(1000, Token);
        Assert.Equal(3, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        await using var moved = await world.OpenAsync(moves, [Desk()]);
        await moved.UntilAsync("ready");

        await watcher.UntilAsync(() => Told(watcher) == before + 1, "the contact that did not come back", TimeSpan.FromSeconds(15));
        Assert.Equal(2, await world.System().Live.Presence.CountAsync("desk", "a", Token));
        await SettleAsync();
        Assert.Equal(before + 1, Told(watcher));
    }
}
