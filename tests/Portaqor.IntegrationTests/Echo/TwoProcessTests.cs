using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Npgsql;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Live updates on two instances that are processes of their own, behind a proxy without sticky sessions.</summary>
public sealed class TwoProcessTests(PostgresFixture postgres)
{
    /// <summary>Set it to 15 for the recording of 15 minutes. Without it, one round of every kind of stop takes less than a minute.</summary>
    private const string Minutes = "PORTAQOR_TESTS_LIVE_MINUTES";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    private enum Stop
    {
        Kill,
        Signal,
        Freeze,
        Notifications,
        Everything,
    }

    /// <summary>
    /// Three pages in the browser client, numbered messages all the time, and the instance that holds a stream is killed, stopped or frozen, the
    /// connections for notifications are ended, or all instances are gone for a moment. Streams also end with their token and at their planned
    /// time. In the end every page has every message that was accepted.
    /// </summary>
    [Fact]
    public async Task No_accepted_message_is_missing_while_instances_are_stopped_at_random()
    {
        var recorded = Environment.GetEnvironmentVariable(Minutes) is { Length: > 0 } text ? TimeSpan.FromMinutes(double.Parse(text, CultureInfo.InvariantCulture)) : (TimeSpan?)null;
        var seed = Random.Shared.Next();
        var random = new Random(seed);
        var clock = Stopwatch.StartNew();
        void Record(string line) => Output.WriteLine($"{clock.Elapsed:mm\\:ss\\.f} {line}");

        await using var cluster = await LiveCluster.StartAsync(postgres, new() { ["Portaqor:Live:StreamDuration"] = recorded is null ? "00:00:06" : "00:00:45" });
        // A portal gives its tokens a lifetime, and no stream lasts longer than its token.
        cluster.Portal.TokenLifetime = recorded is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(1);
        var hosts = new List<ProductProcess> { await cluster.StartHostAsync(), await cluster.StartHostAsync() };
        cluster.Balance(hosts);
        var contacts = Enumerable.Range(0, 3).Select(_ => cluster.AddContact()).ToList();
        var pages = contacts.Select(cluster.OpenPage).ToList();
        await using var closing = new Pages(pages);
        foreach (var page in pages) await page.UntilAsync("""["ready"]""", TimeSpan.FromSeconds(20));
        await using var writers = Writers.Start(cluster, TimeSpan.FromMilliseconds(150), 2);
        Record($"Seed {seed}. Two instances, three pages, two writers.");

        var stops = 0;
        if (recorded is null)
        {
            var all = Enum.GetValues<Stop>().ToArray();
            random.Shuffle(all);
            foreach (var stop in all) await StopAsync(stop, TimeSpan.FromSeconds(2));
        }
        else
        {
            while (clock.Elapsed < recorded)
            {
                // A frozen instance sometimes stays silent for longer than the 40 seconds after which a page gives its stream up.
                var stop = (Stop)random.Next(5);
                await StopAsync(stop, stop is Stop.Freeze && random.Next(3) == 0 ? TimeSpan.FromSeconds(45) : TimeSpan.FromSeconds(random.Next(1, 8)));
                await Task.Delay(TimeSpan.FromSeconds(random.Next(3, 20)), Token);
                Record($"{writers.Accepted.Count} of {writers.Sent} messages accepted. Received: {string.Join(", ", pages.Select(page => LiveCluster.Numbers(page).Distinct().Count()))}.");
            }
        }

        // Some messages after the last stop, so that the end is not the only proof.
        var before = writers.Accepted.Count;
        await Eventually.TrueAsync(() => writers.Accepted.Count > before + 20, TimeSpan.FromSeconds(30), "messages after the last stop");
        await writers.StopAsync();

        var accepted = writers.Accepted.Keys.ToList();
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            var missing = new List<int>();
            await page.UntilAsync(() => (missing = [.. accepted.Except(LiveCluster.Numbers(page))]).Count == 0, $"every accepted message on page {index}", TimeSpan.FromSeconds(60));
            var received = LiveCluster.Numbers(page);
            var follows = cluster.Proxy.Follows.Where(follow => follow.Contact == contacts[index]).ToList();
            Record($"Page {index}: {missing.Count} of {accepted.Count} accepted messages missing, {received.Count - received.Distinct().Count()} came twice, "
                + $"{follows.Count(follow => follow.IsStream)} streams and {follows.Count(follow => !follow.IsStream)} questions, {Count(page, "reset")} resets.");
            Assert.DoesNotContain(page.Lines, line => line.StartsWith("""["end",""", StringComparison.Ordinal));
        }

        Record($"{writers.Sent} messages sent, {accepted.Count} accepted, {stops} stops in {clock.Elapsed:mm\\:ss}.");
        Assert.True(accepted.Count > (recorded ?? TimeSpan.FromSeconds(20)).TotalSeconds * 4, $"Only {accepted.Count} messages were accepted.");

        async Task StopAsync(Stop stop, TimeSpan away)
        {
            stops++;
            var page = random.Next(pages.Count);
            // The instance of the page's latest stream. Right after another stop the page may have none of them yet.
            var holds = hosts.FirstOrDefault(host => host.Url == cluster.Proxy.Follows.LastOrDefault(follow => follow.Contact == contacts[page])?.Target);
            var holder = holds ?? hosts[random.Next(hosts.Count)];
            var seen = cluster.Proxy.Follows.Count;
            var what = stop switch
            {
                Stop.Everything => "all instances",
                Stop.Notifications => "the listening connections of all instances",
                _ => $"the instance on port {holder.Url.Port}" + (holds is null ? "" : $", which holds page {page}"),
            };
            Record($"{stop}: {what}, for {away.TotalSeconds:0} s.");
            switch (stop)
            {
                case Stop.Kill:
                case Stop.Signal:
                    hosts.Remove(holder);
                    cluster.Balance(hosts);
                    if (stop is Stop.Kill) await holder.KillAsync();
                    else Assert.Equal(0, await holder.StopAsync());
                    // The page finds the other instance.
                    if (holds is not null)
                    {
                        await Eventually.TrueAsync(() => cluster.Proxy.Follows.Skip(seen).Any(follow => follow.Contact == contacts[page] && follow.Target != holder.Url),
                            TimeSpan.FromSeconds(30), "a new stream on the other instance");
                    }

                    await Task.Delay(away, Token);
                    hosts.Add(await cluster.StartHostAsync());
                    cluster.Balance(hosts);
                    break;
                case Stop.Freeze:
                    holder.Freeze();
                    await Task.Delay(away, Token);
                    holder.Resume();
                    break;
                case Stop.Notifications:
                    var ended = 0L;
                    for (var time = 0; time < 5; time++)
                    {
                        ended += await cluster.ScalarAsync<long>("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN%'");
                        await Task.Delay(200, Token);
                    }

                    Assert.True(ended >= 2, $"Only {ended} listening connections were ended.");
                    break;
                default:
                    cluster.Balance();
                    foreach (var host in hosts) await host.KillAsync();
                    hosts.Clear();
                    await Task.Delay(away, Token);
                    hosts.Add(await cluster.StartHostAsync());
                    hosts.Add(await cluster.StartHostAsync());
                    cluster.Balance(hosts);
                    break;
            }
        }

        static int Count(LivePage page, string name) => page.Lines.Count(line => line == $"""["{name}"]""");
    }

    /// <summary>With one instance: what was accepted before it was killed, and what was written while none ran, reaches the page after the restart.</summary>
    [Fact]
    public async Task With_one_instance_a_restart_loses_no_message()
    {
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var host = await cluster.StartHostAsync();
        cluster.Balance(host);
        await using var page = cluster.OpenPage(cluster.AddContact());
        await page.UntilAsync("""["ready"]""", TimeSpan.FromSeconds(20));
        await using var writers = Writers.Start(cluster, TimeSpan.FromMilliseconds(30), 4);
        await Eventually.TrueAsync(() => writers.Accepted.Count > 30);

        cluster.Balance();
        await host.KillAsync();
        // As a process without pages writes them, or another system through SQL of the product.
        await using (var command = cluster.Database.CreateCommand(
            """
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload)
            SELECT 'main', 'customers', 'main/customers/scope/room/r1', 'message', 'numbered', jsonb_build_object('number', n) FROM generate_series(1000000, 1000019) n
            """))
        {
            await command.ExecuteNonQueryAsync(Token);
        }

        var before = writers.Accepted.Count;
        cluster.Balance(await cluster.StartHostAsync());
        await Eventually.TrueAsync(() => writers.Accepted.Count > before + 30, TimeSpan.FromSeconds(30));
        await writers.StopAsync();

        var expected = writers.Accepted.Keys.Concat(Enumerable.Range(1000000, 20)).ToList();
        await page.UntilAsync(() => !expected.Except(LiveCluster.Numbers(page)).Any(), "every message", TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("""["reset"]""", page.Lines);
    }

    [Fact]
    public Task Nothing_is_missed_when_streams_end_with_their_token() => NothingIsMissedAtReopeningsAsync("00:03:20", TimeSpan.FromSeconds(3));

    [Fact]
    public Task Nothing_is_missed_between_the_planned_end_of_a_stream_and_the_next_one() => NothingIsMissedAtReopeningsAsync("00:00:02", TimeSpan.FromMinutes(15));

    /// <summary>Two instances claim the same key at the same moment: one of them wins. A claim ends by itself.</summary>
    [Fact]
    public async Task Of_two_simultaneous_claims_on_two_instances_exactly_one_wins()
    {
        const int Rounds = 1000;
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var (first, second) = (await cluster.StartHostAsync(), await cluster.StartHostAsync());
        var (ada, bram) = (cluster.AddContact(), cluster.AddContact());
        var wins = (Ada: 0, Bram: 0);
        await Parallel.ForEachAsync(Enumerable.Range(0, Rounds), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token }, async (round, token) =>
        {
            var room = $"round-{round}";
            using var start = new Barrier(2);
            var held = await Task.WhenAll(TogetherAsync(first, ada, "ada"), TogetherAsync(second, bram, "bram"));
            Assert.True(held[0] ^ held[1], $"Round {round}: {held[0]} and {held[1]}");
            var owner = (await cluster.DoAsync(second.Url, ada, "state.get", new { room, name = "lock" })).Json.GetProperty("items")[0].GetProperty("status").GetString();
            Assert.Equal(held[0] ? "ada" : "bram", owner);
            if (held[0]) Interlocked.Increment(ref wins.Ada);
            else Interlocked.Increment(ref wins.Bram);

            Task<bool> TogetherAsync(ProductProcess host, Guid contact, string by) => Task.Run(async () =>
            {
                start.SignalAndWait(token);
                return await ClaimAsync(host, contact, room, "lock", by);
            }, token);
        });

        Output.WriteLine($"Wins: {wins}.");
        // Otherwise the two did not meet at all.
        Assert.True(wins.Ada > 20 && wins.Bram > 20, $"{wins}");

        // It lives 3 seconds, and ends also when the instance that took it has stopped.
        var clock = Stopwatch.StartNew();
        Assert.True(await ClaimAsync(first, ada, "brief", "brief", "ada"));
        Assert.False(await ClaimAsync(second, bram, "brief", "brief", "bram"));
        await first.KillAsync();
        await Eventually.TrueAsync(() => ClaimAsync(second, bram, "brief", "brief", "bram"), TimeSpan.FromSeconds(10), "the end of the claim");
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));

        async Task<bool> ClaimAsync(ProductProcess host, Guid contact, string room, string name, string by) =>
            (await cluster.DoAsync(host.Url, contact, "claim", new { room, name, by })).Json.GetProperty("isHeld").GetBoolean();
    }

    [Fact]
    public async Task State_of_a_killed_instance_disappears_when_it_expires_and_the_page_is_told()
    {
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var (first, second) = (await cluster.StartHostAsync(), await cluster.StartHostAsync());
        var (ada, bram) = (cluster.AddContact(), cluster.AddContact());
        using var client = cluster.Client(second.Url, bram);
        await using var page = await PageStream.OpenAsync(client, "customers", new { scopes = LiveCluster.Scopes });
        await page.UntilAsync("ready");
        var clock = Stopwatch.StartNew();
        await cluster.DoAsync(first.Url, ada, "state.set", new { room = LiveCluster.Room, name = "brief", entry = "ada", status = "typing" });
        await page.UntilAsync("state");
        Assert.Equal(1, (await ReadAsync()).GetArrayLength());

        await first.KillAsync();

        // It lives 3 seconds, and the sweep that tells the pages runs every 2 seconds on any instance.
        await page.UntilAsync(() => page.Events.Count(received => received.Event == "state") == 2, "the announcement of the end", TimeSpan.FromSeconds(12));
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(12));
        Assert.Equal(0, (await ReadAsync()).GetArrayLength());

        async Task<System.Text.Json.JsonElement> ReadAsync() =>
            (await cluster.DoAsync(second.Url, bram, "state.get", new { room = LiveCluster.Room, name = "brief" })).Json.GetProperty("items");
    }

    /// <summary>
    /// A change on one instance counts on another within a second at the 95th percentile. An instance that gets no notifications reads events once
    /// a second and keeps a decision no longer than its age.
    /// </summary>
    [Fact]
    public async Task A_change_on_one_instance_applies_on_the_other_within_a_second_and_without_notifications_within_the_limit()
    {
        var age = TimeSpan.FromSeconds(5);
        await using var cluster = await LiveCluster.StartAsync(postgres);
        var (first, second) = (await cluster.StartHostAsync(), await cluster.StartHostAsync());
        // Its listener waits in another database, where the notifications of this one never arrive, as behind a wrong pooler.
        var deaf = await cluster.StartHostAsync(new()
        {
            ["Portaqor:Database:DirectConnectionString"] = new NpgsqlConnectionStringBuilder(cluster.ConnectionString) { Database = "postgres" }.ConnectionString,
            ["Portaqor:Decisions:MaxAge"] = age.ToString("c"),
        });
        var admin = cluster.AddContact();

        var events = await EventDelaysAsync(second, 100);
        Output.WriteLine($"Events: {Summary(events)}.");
        Assert.InRange(events[94], TimeSpan.MinValue, TimeSpan.FromSeconds(1));

        var decisions = new ConcurrentBag<TimeSpan>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 100), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token }, async (_, _) =>
        {
            var contact = cluster.AddContact();
            await cluster.DoAsync(second.Url, contact, "ping", new { });
            await cluster.DoAsync(first.Url, admin, "contact.set", new { contactId = contact, isActive = false });
            decisions.Add((await UntilDeniedAsync(second, contact)).New);
        });
        var applied = decisions.Order().ToList();
        Output.WriteLine($"Decisions: {Summary(applied)}.");
        Assert.InRange(applied[94], TimeSpan.Zero, TimeSpan.FromSeconds(1));

        // Without notifications: events by the reading every second.
        var late = await EventDelaysAsync(deaf, 30);
        Output.WriteLine($"Events without notifications: {Summary(late)}.");
        Assert.InRange(late[^1], TimeSpan.Zero, TimeSpan.FromSeconds(2));
        // Otherwise it was not deaf, and this half proved nothing.
        Assert.True(late[late.Count / 2] > TimeSpan.FromMilliseconds(100), $"Middle {late[late.Count / 2].TotalMilliseconds:0} ms.");

        // Decisions by their age.
        var contacts = Enumerable.Range(0, 8).Select(_ => cluster.AddContact()).ToList();
        foreach (var contact in contacts) await cluster.DoAsync(deaf.Url, contact, "ping", new { });
        foreach (var contact in contacts) await cluster.DoAsync(first.Url, admin, "contact.set", new { contactId = contact, isActive = false });
        foreach (var contact in contacts) await cluster.DoAsync(deaf.Url, contact, "ping", new { });
        var aged = await Task.WhenAll(contacts.Select(contact => UntilDeniedAsync(deaf, contact)));
        Output.WriteLine($"Decisions without notifications: {string.Join(", ", aged.Select(time => $"{time.New.TotalSeconds:0.0} s"))} after the last check.");
        Assert.All(aged, time => Assert.InRange(time.Old, TimeSpan.Zero, age));

        async Task<(TimeSpan Old, TimeSpan New)> UntilDeniedAsync(ProductProcess host, Guid contact)
        {
            var watch = Stopwatch.StartNew();
            var old = TimeSpan.Zero;
            while (true)
            {
                var asked = watch.Elapsed;
                var answer = await cluster.RunAsync(host.Url, contact, "ping", new { });
                if (answer.Status == 403) return (old, asked);
                Assert.True(answer.Status == 200, answer.Text);
                old = asked;
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The other instance never noticed.");
                await Task.Delay(20, Token);
            }
        }

        // From the answer of the first instance to the arrival on a page of the other one.
        async Task<List<TimeSpan>> EventDelaysAsync(ProductProcess host, int count)
        {
            var writer = cluster.AddContact();
            using var client = cluster.Client(host.Url, cluster.AddContact());
            await using var page = await PageStream.OpenAsync(client, "customers", new { scopes = LiveCluster.Scopes });
            await page.UntilAsync("ready");
            var delays = new List<TimeSpan>();
            for (var number = 1; number <= count; number++)
            {
                await cluster.DoAsync(first.Url, writer, "say", new { room = LiveCluster.Room, number });
                var watch = Stopwatch.StartNew();
                var expected = "{\"type\":\"numbered\",\"scope\":\"room\",\"key\":\"r1\",\"data\":{\"number\": " + number + "}}";
                await page.UntilAsync(() => page.Events.Any(received => received.Data == expected), $"message {number}", TimeSpan.FromSeconds(5));
                delays.Add(watch.Elapsed);
                // Not in step with the reading once a second.
                await Task.Delay(Random.Shared.Next(10, 120), Token);
            }

            return [.. delays.Order()];
        }

        static string Summary(List<TimeSpan> sorted) =>
            $"middle {sorted[sorted.Count / 2].TotalMilliseconds:0} ms, 95th {sorted[(sorted.Count * 95 / 100) - 1].TotalMilliseconds:0} ms, longest {sorted[^1].TotalMilliseconds:0} ms of {sorted.Count}";
    }

    /// <summary>Every reopening takes a moment, in which messages are written.</summary>
    private async Task NothingIsMissedAtReopeningsAsync(string streamDuration, TimeSpan tokenLifetime)
    {
        await using var cluster = await LiveCluster.StartAsync(postgres, new() { ["Portaqor:Live:StreamDuration"] = streamDuration });
        cluster.Portal.TokenLifetime = tokenLifetime;
        cluster.Balance(await cluster.StartHostAsync(), await cluster.StartHostAsync());
        cluster.Proxy.StreamDelay = TimeSpan.FromMilliseconds(300);
        var contact = cluster.AddContact();
        await using var page = cluster.OpenPage(contact);
        await page.UntilAsync("""["ready"]""", TimeSpan.FromSeconds(20));
        await using var writers = Writers.Start(cluster, TimeSpan.FromMilliseconds(50), 1);

        await Eventually.TrueAsync(() => cluster.Proxy.Follows.Count(follow => follow.Contact == contact && follow.IsStream) >= 5, TimeSpan.FromSeconds(30), "five streams");
        await writers.StopAsync();

        var accepted = writers.Accepted.Keys.ToList();
        await page.UntilAsync(() => !accepted.Except(LiveCluster.Numbers(page)).Any(), "every message", TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("""["reset"]""", page.Lines);
        Assert.DoesNotContain(cluster.Proxy.Follows, follow => follow.Contact == contact && !follow.IsStream);
        // Both instances had streams of this page: no session sticks to one.
        Assert.Equal(2, cluster.Proxy.Follows.Where(follow => follow.Contact == contact).Select(follow => follow.Target).Distinct().Count());
    }

    private sealed class Pages(IReadOnlyList<LivePage> pages) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var page in pages) await page.DisposeAsync();
        }
    }

    /// <summary>Sends numbered messages through the proxy until it is stopped.</summary>
    private sealed class Writers : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        private Task _running = Task.CompletedTask;
        private int _number;

        /// <summary>The messages that an instance answered with success.</summary>
        public ConcurrentDictionary<int, bool> Accepted { get; } = new();

        public int Sent => _number;

        public static Writers Start(LiveCluster cluster, TimeSpan pause, int count)
        {
            var writers = new Writers();
            writers._running = Task.WhenAll(Enumerable.Range(0, count).Select(_ => writers.WriteAsync(cluster, cluster.AddContact(), pause)));
            return writers;
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await _running;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
        }

        private async Task WriteAsync(LiveCluster cluster, Guid contact, TimeSpan pause)
        {
            while (!_stop.IsCancellationRequested)
            {
                var number = Interlocked.Increment(ref _number);
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var answer = await cluster.RunAsync(cluster.Proxy.Url, contact, "say", new { room = LiveCluster.Room, number }, limit.Token);
                    if (answer.Status == 200) Accepted[number] = true;
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
                {
                    // Nobody knows whether it was stored. The page may get it or not.
                }

                await Task.Delay(pause, CancellationToken.None);
            }
        }
    }
}
