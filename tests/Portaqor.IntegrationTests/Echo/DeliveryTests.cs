using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Events arrive on every instance, once, in order and without a gap.</summary>
public sealed class DeliveryTests(EchoFixture fixture) : IClassFixture<EchoFixture>
{
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly string _key = Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EchoWorld World => fixture.World;

    private object[] Scopes => [new { name = "topic", key = _key }];

    private string Changed => $$"""changed {"scope":"topic","key":"{{_key}}"}""";

    [Fact]
    public async Task An_event_is_stored_with_the_state_that_it_describes_or_not_at_all()
    {
        await using var stream = await World.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        var units = World.First.Services.GetRequiredService<WorkUnits>();
        var (failing, working) = (units.Begin(), units.Begin());
        var call = World.Call(_contact);

        foreach (var work in new[] { failing, working })
        {
            await call.InUnitOfWorkAsync(work, async () =>
            {
                await call.Live.ChangedAsync("topic", _key, Token);
                await call.Live.SendAsync("topic", _key, new Comment(work == failing ? "never" : "stored"), Token);
                return 0;
            });
        }

        failing.Add(WorkPhase.Write, "SELECT portaqor.require(false, 'PQ004')", []);
        await Assert.ThrowsAsync<PortaqorException>(() => failing.CommitAsync(Token));
        await working.CommitAsync(Token);

        await stream.ShowsAsync(Changed, $$$"""message {"type":"comment.added","scope":"topic","key":"{{{_key}}}","data":{"text": "stored", "number": 0}}""");
    }

    [Fact]
    public async Task Changes_that_commit_in_reverse_order_both_arrive_in_the_order_of_their_positions()
    {
        await using var here = await World.OpenAsync(_contact, Scopes);
        await using var there = await World.OpenAsync(_contact, Scopes, on: fixture.Second);
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");
        await using var first = await BeginAsync();
        await first.InsertAsync(1);
        await using var second = await BeginAsync();
        await second.InsertAsync(2);

        await second.CommitAsync();
        World.First.Services.GetRequiredService<IChangeSignal>().Ring(Hints.Event);
        await Task.Delay(300, Token);
        // The first transaction is still open. If the second event was sent now, a page that reconnects behind it would never get the first.
        Assert.Single(here.Events);
        await first.CommitAsync();

        foreach (var stream in new[] { here, there })
        {
            await stream.UntilAsync(() => stream.Events.Count == 3, "both events");
            Assert.Equal(["1", "2"], stream.Events.Skip(1).Select(Number));
        }
    }

    [Fact]
    public async Task Thousands_of_events_from_overlapping_transactions_arrive_once_and_in_order()
    {
        const int Writers = 12, Rounds = 60, RoundsPerGroup = 10;
        await using var here = await World.OpenAsync(_contact, Scopes);
        await using var there = await World.OpenAsync(_contact, Scopes, on: fixture.Second);
        await here.UntilAsync("ready");
        await there.UntilAsync("ready");
        var randoms = Enumerable.Range(0, Writers).Select(writer => new Random(writer)).ToArray();
        var (moving, reopened) = (new List<PageEventText>(), 0);
        string? position = null;

        // Start each group with a connected page even when all writers are faster than a few random reconnects.
        for (var start = 0; start < Rounds; start += RoundsPerGroup)
        {
            Task? writing = null;
            try
            {
                do
                {
                    await using var stream = await OpenAsync();
                    await stream.UntilAsync("ready");
                    writing ??= WriteAsync(start);
                    await Task.Delay(Random.Shared.Next(5, 150), Token);
                    Record(stream);
                }
                while (!writing.IsCompleted);
            }
            finally
            {
                if (writing is not null) await writing;
            }
        }

        var expected = await PositionsAsync();
        Assert.True(expected.Count > 2000, $"Only {expected.Count} events were written.");
        await using (var last = await OpenAsync())
        {
            await last.UntilAsync("ready");
            await last.UntilAsync(() => last.Position == expected[^1], "the last position after reconnecting", TimeSpan.FromSeconds(30));
            Record(last);
        }

        foreach (var stream in new[] { here, there })
        {
            await stream.UntilAsync(() => stream.Events.Count > expected.Count, "event of the last transaction", TimeSpan.FromSeconds(30));
            Assert.Equal(expected, stream.Events.Skip(1).Select(received => received.Id!));
        }

        // A page that opens a new stream all the time, each time on the other instance, can get an event twice. It misses none.
        Assert.True(reopened > 5, $"The page came back only {reopened} times.");
        Assert.Equal(expected, moving.Where(received => received.Event == "message").Select(received => received.Id!).Distinct());
        Assert.DoesNotContain(moving, received => received.Event == "reset");

        Task<PageStream> OpenAsync() => World.OpenAsync(_contact, Scopes, after: position, on: reopened++ % 2 == 0 ? World.First : fixture.Second);

        void Record(PageStream stream)
        {
            var received = stream.Events;
            moving.AddRange(received);
            position = received.LastOrDefault(item => item.Id is not null)?.Id ?? position;
        }

        Task WriteAsync(int firstRound) => Task.WhenAll(Enumerable.Range(0, Writers).Select(writer => Task.Run(async () =>
        {
            var random = randoms[writer];
            for (var round = firstRound; round < Math.Min(firstRound + RoundsPerGroup, Rounds); round++)
            {
                await using var transaction = await BeginAsync();
                for (var count = random.Next(1, 8); count > 0; count--)
                {
                    await transaction.InsertAsync(writer * 1000 + round);
                    if (random.Next(4) == 0) await Task.Delay(random.Next(12), Token);
                }

                if (random.Next(10) == 0) await transaction.RollbackAsync();
                else await transaction.CommitAsync();
                World.First.Services.GetRequiredService<IChangeSignal>().Ring(Hints.Event);
            }
        }, Token)));
    }

    [Fact]
    public async Task After_ready_every_later_change_arrives()
    {
        const int Pages = 100;
        using var done = new CancellationTokenSource();
        // The number is taken before the insert, so everything written after a page saw `ready` has a higher one.
        var number = 0;
        var writing = Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                await using var transaction = await BeginAsync();
                await transaction.InsertAsync(Interlocked.Increment(ref number));
                await transaction.CommitAsync();
                // Without it the reader is so late that a gap at the opening would not show.
                World.First.Services.GetRequiredService<IChangeSignal>().Ring(Hints.Event);
                await Task.Delay(1, CancellationToken.None);
            }
        })));
        await Eventually.TrueAsync(() => number > 20);

        var pages = await Task.WhenAll(Enumerable.Range(0, Pages).Select(async index =>
        {
            await Task.Delay(index * 10, Token);
            var stream = await World.OpenAsync(Guid.CreateVersion7(), Scopes, on: index % 2 == 0 ? World.First : fixture.Second);
            await stream.UntilAsync("ready", TimeSpan.FromSeconds(30));
            return (Stream: stream, From: Volatile.Read(ref number));
        }));
        await Task.Delay(300, Token);
        // Every page must have something to miss, also when a busy computer holds the writers back.
        var newest = pages.Max(page => page.From);
        await Eventually.TrueAsync(() => Volatile.Read(ref number) > newest);
        await done.CancelAsync();
        await writing;

        foreach (var (stream, from) in pages)
        {
            var expected = Enumerable.Range(from + 1, number - from).ToHashSet();
            Assert.NotEmpty(expected);
            await stream.UntilAsync(() => stream.Events.Skip(1).Select(Number).Select(int.Parse).ToHashSet().IsSupersetOf(expected), $"every event after {from}", TimeSpan.FromSeconds(30));
            await stream.DisposeAsync();
        }
    }

    [Fact]
    public async Task Without_notifications_events_arrive_within_about_a_second()
    {
        await using var there = await World.OpenAsync(_contact, Scopes, on: fixture.Second);
        await there.UntilAsync("ready");
        await World.ChangeAsync(_key);
        await there.UntilAsync("changed");

        // As a failover or an administrator ends it. No hint can arrive until the listener is back.
        var watch = Stopwatch.StartNew();
        Assert.True(Convert.ToInt32(await World.ScalarAsync(
            "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'"), System.Globalization.CultureInfo.InvariantCulture) >= 2);
        for (var count = 2; count < 6; count++)
        {
            await using (var transaction = await BeginAsync())
            {
                await transaction.InsertAsync(count);
                await transaction.CommitAsync();
            }

            await there.UntilAsync(() => there.Events.Any(received => received.Event == "message" && Number(received) == $"{count}"), $"event {count}", TimeSpan.FromSeconds(3));
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"Four events took {watch.Elapsed}.");
    }

    [Fact]
    public async Task One_change_of_a_shared_scope_reaches_the_pages_of_both_sites_once()
    {
        object[] scopes = [new { name = "shared", key = _key }];
        await using var customers = await World.OpenAsync(_contact, scopes);
        await using var partners = await World.OpenAsync(_contact, scopes, site: "partners", on: fixture.Second);
        await customers.UntilAsync("ready");
        await partners.UntilAsync("ready");

        // A system that works for both sites. The scope has one topic for them.
        await World.System("customers", "partners").Live.ChangedAsync("shared", _key, Token);
        await World.Call(_contact, site: "customers").Live.SendAsync("shared", _key, new Presence("here"), Token);

        foreach (var stream in new[] { customers, partners })
        {
            await stream.ShowsAsync(
                $$"""changed {"scope":"shared","key":"{{_key}}"}""", $$$"""message {"type":"shared.note","scope":"shared","key":"{{{_key}}}","data":{"status": "here"}}""");
        }
    }

    [Fact]
    public async Task Another_site_and_another_environment_never_get_an_event()
    {
        await using var customers = await World.OpenAsync(_contact, Scopes);
        await using var partners = await World.OpenAsync(_contact, Scopes, site: "partners");
        await using var shop = await World.OpenAsync(_contact, Scopes, site: "shop");
        await using var other = await World.OpenAsync(Guid.CreateVersion7(), Scopes);
        foreach (var stream in new[] { customers, partners, shop, other }) await stream.UntilAsync("ready");

        await World.Call(_contact).Live.SendToContactAsync(_contact, new Greeting("customers"), Token);
        await World.Call(_contact, site: "partners").Live.ChangedAsync("topic", _key, Token);
        await World.Call(_contact, site: "shop").Live.SendAsync("topic", _key, new Comment("shop"), Token);
        await World.ChangeAsync(_key);

        await customers.ShowsAsync("""message {"type":"greeting","data":{"text": "customers"}}""", Changed);
        await partners.ShowsAsync(Changed);
        await shop.ShowsAsync($$$"""message {"type":"comment.added","scope":"topic","key":"{{{_key}}}","data":{"text": "shop", "number": 0}}""");
        await other.ShowsAsync(Changed);
    }

    private static string Number(PageEventText received) => System.Text.Json.JsonElement.Parse(received.Data).GetProperty("data").GetProperty("number").ToString();

    private async Task<List<string>> PositionsAsync()
    {
        var mark = World.First.Services.GetRequiredService<LiveStreams>().State!.Mark;
        await using var command = World.First.Services.GetRequiredService<IDatabase>().Source.CreateCommand(
            "SELECT tx::text || '.' || seq FROM portaqor.event WHERE topic = $1 ORDER BY tx, seq");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = $"main/customers/scope/topic/{_key}" });
        await using var reader = await command.ExecuteReaderAsync(Token);
        var positions = new List<string>();
        while (await reader.ReadAsync(Token)) positions.Add($"{mark}.{reader.GetString(0)}");
        return positions;
    }

    private async Task<Writer> BeginAsync()
    {
        var connection = await World.First.Services.GetRequiredService<IDatabase>().OpenAsync(CancellationToken.None);
        return new Writer(connection, await connection.BeginTransactionAsync(CancellationToken.None), $"main/customers/scope/topic/{_key}");
    }

    /// <summary>An open transaction that writes numbered messages.</summary>
    private sealed class Writer(NpgsqlConnection connection, NpgsqlTransaction transaction, string topic) : IAsyncDisposable
    {
        public async Task InsertAsync(int number)
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload) VALUES ('main', 'customers', $1, 'message', 'comment.added', jsonb_build_object('number', $2))",
                connection, transaction)
            {
                Parameters = { new NpgsqlParameter<string> { TypedValue = topic }, new NpgsqlParameter<int> { TypedValue = number } },
            };
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        public Task CommitAsync() => transaction.CommitAsync();

        public Task RollbackAsync() => transaction.RollbackAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
