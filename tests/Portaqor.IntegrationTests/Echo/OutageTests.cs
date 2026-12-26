using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>They hold back every database of the shared server, or measure memory, so nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(OutageTests), DisableParallelization = true)]
public sealed class RunsAlone;

/// <summary>Late events, a database that is away, pages that do not read, and an instance that stops.</summary>
[Collection(nameof(OutageTests))]
public sealed class OutageTests(PostgresFixture postgres)
{
    private readonly Guid _contact = Guid.CreateVersion7();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static object[] Scopes => [new { name = "topic", key = "a" }];

    [Fact]
    public async Task A_long_transaction_in_any_database_of_the_server_is_told_to_the_pages_and_loses_nothing()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        await using var stream = await world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        await using var client = LivePage.Start(world.First, Guid.CreateVersion7(), world.First.Url, Scopes, []);
        await client.UntilAsync("[\"ready\"]");
        var neighbour = await Storage.Schema.CreateDatabaseAsync(postgres);
        await using var source = NpgsqlDataSource.Create(neighbour);
        await using var connection = await source.OpenConnectionAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (var command = new NpgsqlCommand("SELECT pg_current_xact_id()", connection, transaction)) await command.ExecuteScalarAsync(Token);

        // As if it had waited for 28 seconds already.
        await InsertAsync(world, "28 seconds", 1);
        await InsertAsync(world, "0 seconds", 2);
        Assert.Equal(["ready"], stream.Events.Select(received => received.Event));
        await stream.UntilAsync("reset");
        Assert.Equal("""{"reason":"delayed"}""", stream.Events[^1].Data);
        await using var late = await world.OpenAsync(Guid.CreateVersion7(), Scopes, after: stream.Position);
        await late.UntilAsync("reset");
        Assert.Equal(["ready {\"refused\":[]}", "reset {\"reason\":\"delayed\"}"], late.Events.Select(received => received.ToString()));
        Assert.Equal("delayed", (await world.AskAsync(_contact, Scopes, after: stream.Position)).Body.GetProperty("reset").GetString());
        // The browser client asks again and again by itself. The test has shortened its five seconds.
        await client.UntilAsync(() => Resets() >= 4, "repeated questions");
        Assert.DoesNotContain(client.Lines, line => line.StartsWith("[\"message", StringComparison.Ordinal));

        await transaction.RollbackAsync(Token);
        foreach (var page in new[] { stream, late })
        {
            await page.UntilAsync(() => page.Events.Count == 5, "the events and the end of the delay");
            Assert.Equal(["ready", "reset", "message", "message", "ready"], page.Events.Select(received => received.Event));
        }

        Assert.Equal("null", (await world.AskAsync(_contact, Scopes, after: stream.Position)).Body.GetProperty("reset").GetRawText());
        await client.UntilAsync(() => client.Lines.Count(line => line == "[\"ready\"]") == 2, "the end of the delay");
        Assert.Equal(2, client.Lines.Count(line => line.StartsWith("[\"message", StringComparison.Ordinal)));
        var asked = Resets();
        await Task.Delay(500, Token);
        Assert.Equal(asked, Resets());

        int Resets() => client.Lines.Count(line => line == "[\"reset\"]");
    }

    /// <summary>A dump that is restored on the same server keeps everything that tells one history from another. The pause says that it is one.</summary>
    [Theory]
    [InlineData("true", new[] { "ready", "reset" })]
    [InlineData("false", new[] { "ready", "ready" })]
    public async Task A_page_that_comes_back_to_a_service_that_started_paused_reads_its_state_again(string paused, string[] expected)
    {
        string position, database;
        await using (var before = await EchoWorld.StartAsync(postgres, oneSite: true))
        {
            await using var stream = await before.OpenAsync(_contact, Scopes);
            await stream.UntilAsync("ready");
            await before.ChangeAsync("a");
            await stream.UntilAsync("changed");
            (position, database) = (stream.Position!, before.Database);
        }

        await using var after = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Paused"] = paused }, oneSite: true, database: database);
        await using var again = await after.OpenAsync(_contact, Scopes, after: position);
        await again.UntilAsync(() => again.Events.Count == 2, "the answer to the old position");
        Assert.Equal(expected, again.Events.Select(received => received.Event));
    }

    [Fact]
    public async Task While_the_database_is_away_streams_stay_and_then_go_on()
    {
        var time = new FastTime(20);
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:01:00", ["Portaqor:Live:StreamDuration"] = "00:30:00" }, time, oneSite: true);
        await using var stream = await world.OpenAsync(_contact, Scopes);
        await stream.UntilAsync("ready");
        await world.ChangeAsync("a");
        await stream.UntilAsync("changed");
        var position = stream.Position;
        var name = new NpgsqlConnectionStringBuilder(world.Database).Database!;
        await using var server = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(world.Database) { Database = "postgres", Pooling = false }.ConnectionString);

        await using (var command = server.CreateCommand($"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS false")) await command.ExecuteNonQueryAsync(Token);
        await using (var command = server.CreateCommand($"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = '{name}'")) await command.ExecuteScalarAsync(Token);
        await stream.UntilAsync("reset");
        Assert.Equal("""{"reason":"delayed"}""", stream.Events[^1].Data);
        Assert.False(stream.HasEnded);
        // Nobody can tell what a page missed. It must not hear that this is nothing.
        Assert.Equal(503, (await world.AskAsync(_contact, Scopes, after: stream.Events[0].Id)).Status);
        await using (var broken = await world.OpenAsync(_contact, Scopes, after: stream.Events[0].Id))
        {
            await broken.UntilAsync(() => broken.HasEnded, "end of the connection");
            Assert.DoesNotContain(broken.Events, received => received.Event is "end" or "changed");
            Assert.Equal(stream.Events[0].Id, broken.Position);
        }


        await using (var command = server.CreateCommand($"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS true")) await command.ExecuteNonQueryAsync(Token);
        await stream.UntilAsync(() => stream.Events[^1].Event == "ready", "the end of the delay");
        await Eventually.PassesAsync(() => world.ChangeAsync("a"));
        await stream.UntilAsync(() => stream.Events[^1].Event == "changed", "the next event");
        await using var again = await world.OpenAsync(_contact, Scopes, after: position);
        await again.UntilAsync("changed");
        Assert.DoesNotContain(again.Events, received => received.Event == "reset");
    }

    [Fact]
    public async Task A_page_that_does_not_read_is_disconnected_and_does_not_delay_the_others()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:00:06" }, oneSite: true);
        var streams = world.First.Services.GetRequiredService<LiveStreams>();
        var others = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => world.OpenAsync(Guid.CreateVersion7(), Scopes)));
        using var frozen = await FreezeAsync(world);
        await Eventually.TrueAsync(() => streams.Count == 101);
        var before = GC.GetTotalMemory(forceFullCollection: true);

        // 60 KB each: the buffers of the system are full after a few of them. A delivery that waits for the frozen page would take the 6 seconds
        // after which that page is cut off.
        var (text, watch, slowest) = (new string('x', 60_000), Stopwatch.StartNew(), TimeSpan.Zero);
        var abortedAfter = TimeSpan.Zero;
        for (var number = 1; abortedAfter == TimeSpan.Zero && watch.Elapsed < TimeSpan.FromSeconds(20); number++)
        {
            // Far fewer than 256 altogether, so only the time can end the frozen stream.
            for (var large = 0; large < 4 && number <= 15; large++) await world.System().Live.SendAsync("topic", "big", new Comment(text), Token);
            if (streams.Count == 100) abortedAfter = watch.Elapsed;
            var sent = Stopwatch.GetTimestamp();
            await world.System().Live.SendAsync("topic", "a", new Comment("small", number), Token);
            foreach (var other in others) await other.UntilAsync(() => other.Events.Count == number + 1, $"event {number}", TimeSpan.FromSeconds(10));
            if (Stopwatch.GetElapsedTime(sent) is var took && took > slowest) slowest = took;
        }

        Assert.Equal(100, streams.Count);
        Assert.InRange(abortedAfter, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12));
        Assert.True(slowest < TimeSpan.FromSeconds(3), $"One event needed {slowest} until all others had it.");
        Assert.Contains(world.First.Logs.Entries, entry => entry.Contains("did not read its stream", StringComparison.Ordinal));
        // The readers of this test keep every event, the more the faster the computer is: what they keep is let go before the measurement.
        foreach (var other in others) other.Forget();
        var grown = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.True(grown < 20_000_000, $"{grown:N0} bytes are still in use.");
        foreach (var other in others) await other.DisposeAsync();
    }

    [Fact]
    public async Task A_burst_reaches_every_page_that_reads()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var pages = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => world.OpenAsync(Guid.CreateVersion7(), Scopes)));
        foreach (var page in pages) await page.UntilAsync("ready");

        await world.ExecuteAsync(
            """
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload)
            SELECT 'main', 'customers', 'main/customers/scope/topic/a', 'message', 'comment.added', jsonb_build_object('number', n) FROM generate_series(1, 800) n
            """);

        foreach (var page in pages)
        {
            await page.UntilAsync(() => page.Events.Count == 801, "the whole burst", TimeSpan.FromSeconds(30));
            Assert.Equal(Enumerable.Range(1, 800), page.Events.Skip(1).Select(received => System.Text.Json.JsonElement.Parse(received.Data).GetProperty("data").GetProperty("number").GetInt32()));
            await page.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_instance_that_stops_tells_every_page_and_does_not_wait_for_a_frozen_one()
    {
        await using var world = await EchoWorld.StartAsync(postgres, new() { ["Portaqor:Live:SlowReader"] = "00:00:02" }, oneSite: true);
        var second = await world.AddInstanceAsync();
        var pages = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => world.OpenAsync(Guid.CreateVersion7(), Scopes, on: second)));
        foreach (var page in pages) await page.UntilAsync("ready");
        using var frozen = await FreezeAsync(world, second);
        var streams = second.Services.GetRequiredService<LiveStreams>();
        await Eventually.TrueAsync(() => streams.Count == 41);
        for (var count = 0; count < 60; count++) await world.System().Live.SendAsync("topic", "big", new Comment(new string('x', 60_000)), Token);

        var watch = Stopwatch.StartNew();
        await second.StopAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"The stop took {watch.Elapsed}.");
        Assert.Equal(0, streams.Count);
        await world.ChangeAsync("a");
        foreach (var page in pages)
        {
            await page.UntilAsync(() => page.HasEnded, "end");
            Assert.Equal("""end {"reason":"restart"}""", page.Events[^1].ToString());
            // Nothing is lost on the way to the other instance.
            await using var again = await world.OpenAsync(Guid.CreateVersion7(), Scopes, after: page.Position);
            await again.UntilAsync("changed");
            await page.DisposeAsync();
        }
    }

    [Fact]
    public async Task State_ends_also_when_the_instance_that_set_it_has_stopped()
    {
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var second = await world.AddInstanceAsync();
        await using var page = await world.OpenAsync(_contact, Scopes);
        await page.UntilAsync("ready");

        await world.Call(Guid.CreateVersion7(), second).State.SetAsync("brief", "a", "ada", new Greeting("one second"), Token);
        await page.UntilAsync("state");
        await second.StopAsync();

        // Nobody asks for the sweep here: the other instance does it by itself.
        await page.UntilAsync(() => page.Events.Count(received => received.Event == "state") == 2, "the announcement of the end", TimeSpan.FromSeconds(20));
        Assert.Equal(0L, await world.ScalarAsync("SELECT count(*) FROM portaqor.shared_state"));
    }

    /// <summary>The clients are in this process too, so their sockets are measured first with requests that wait for nothing else.</summary>
    [Fact]
    public async Task A_thousand_idle_streams_need_little_memory()
    {
        const int Count = 1000;
        await using var world = await EchoWorld.StartAsync(postgres, oneSite: true);
        var streams = world.First.Services.GetRequiredService<LiveStreams>();
        // Warms up everything that is made once.
        using (await FreezeAsync(world)) await Eventually.TrueAsync(() => streams.Count == 1);
        await Eventually.TrueAsync(() => streams.Count == 0);

        var empty = Used();
        var sockets = new List<Socket>();
        // The body never comes, so the edge waits: sockets, connection and request, but no stream.
        for (var index = 0; index < Count; index++) sockets.Add(await FreezeAsync(world, sendBody: false));
        await Task.Delay(500, Token);
        var waiting = Used() - empty;
        sockets.ForEach(socket => socket.Dispose());
        sockets.Clear();
        await Task.Delay(500, Token);

        empty = Used();
        for (var index = 0; index < Count; index++) sockets.Add(await FreezeAsync(world));
        await Eventually.TrueAsync(() => streams.Count == Count, TimeSpan.FromSeconds(30));
        await Task.Delay(500, Token);
        var streaming = Used() - empty;
        var threads = ThreadPool.ThreadCount;
        sockets.ForEach(socket => socket.Dispose());
        await Eventually.TrueAsync(() => streams.Count == 0, TimeSpan.FromSeconds(30));

        TestContext.Current.TestOutputHelper?.WriteLine($"Bytes for each stream: {streaming / Count:N0}. For each request that only waits: {waiting / Count:N0}. Threads: {threads}.");
        Assert.True(streaming / Count < 40_000, $"{streaming / Count:N0} bytes for each stream.");

        static long Used()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            return GC.GetTotalMemory(forceFullCollection: true);
        }
    }

    [Fact]
    public async Task Erasing_a_contact_removes_its_events_and_state()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var other = Guid.CreateVersion7();
        foreach (var contact in new[] { _contact, other })
        {
            await world.Call(contact).Live.SendAsync("topic", "a", new Comment("from the contact"), Token);
            await world.System().Live.SendToContactAsync(contact, new Greeting("to the contact"), Token);
            await world.Call(contact).State.SetAsync("presence", "a", $"{contact}", new Presence("here"), Token);
        }

        var (code, output) = await world.First.RunAsync("contact", "erase", $"{_contact}", "--dataverse-environment", "main");

        Assert.True(code == 0, output);
        foreach (var table in new[] { "event", "shared_state" })
        {
            Assert.Equal(0L, await world.ScalarAsync($"SELECT count(*) FROM portaqor.{table} t WHERE strpos(t::text, '{_contact}') > 0"));
            Assert.NotEqual(0L, await world.ScalarAsync($"SELECT count(*) FROM portaqor.{table} t WHERE strpos(t::text, '{other}') > 0"));
        }
    }

    /// <summary>A page that opens a stream of large messages and never reads.</summary>
    private static async Task<Socket> FreezeAsync(EchoWorld world, Product? on = null, bool sendBody = true)
    {
        using var client = world.Client(Guid.CreateVersion7(), on: on);
        var body = """{"scopes":[{"name":"topic","key":"big"}]}""";
        var request = $"""
            POST /v1/customers/events HTTP/1.1
            Host: {client.BaseAddress!.Authority}
            Origin: {client.DefaultRequestHeaders.GetValues("Origin").Single()}
            Portaqor-Client: 1.0.0
            Authorization: {client.DefaultRequestHeaders.Authorization}
            Accept: text/event-stream
            Content-Type: application/json
            Content-Length: {body.Length}


            """.ReplaceLineEndings("\r\n") + (sendBody ? body : "");
        // Closed with a reset, because thousands of closed connections would keep their ports for minutes.
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096, LingerState = new LingerOption(true, 0) };
        await socket.ConnectAsync(IPAddress.Loopback, client.BaseAddress.Port, Token);
        await socket.SendAsync(Encoding.ASCII.GetBytes(request), Token);
        return socket;
    }

    private static Task InsertAsync(EchoWorld world, string age, int number) => world.ExecuteAsync(
        $$"""
        INSERT INTO portaqor.event (created_at, environment, site, topic, kind, subject, payload)
        VALUES (now() - '{{age}}'::interval, 'main', 'customers', 'main/customers/scope/topic/a', 'message', 'comment.added', '{"number": {{number}}}')
        """);
}
