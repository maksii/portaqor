using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class ChangeSignalTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _connection = null!;
    private Peer _first = null!;
    private Peer _second = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connection = await postgres.CreateDatabaseAsync();
        _first = await Peer.StartAsync(_connection);
        _second = await Peer.StartAsync(_connection);
    }

    public async ValueTask DisposeAsync()
    {
        await _first.DisposeAsync();
        await _second.DisposeAsync();
    }

    [Fact]
    public async Task A_hint_reaches_the_own_and_the_other_instance_once()
    {
        for (var i = 0; i < 5; i++)
        {
            _first.Signal.Ring(Hints.Cancel + i);
            await _second.WaitForAsync(Hints.Cancel + i);
        }

        // A hint of the second comes back to the first, so everything before it has arrived there too.
        _second.Signal.Ring(Hints.Cancel + "last");
        await _first.WaitForAsync(Hints.Cancel + "last");

        Assert.Equal(["0", "1", "2", "3", "4", "last"], _first.Cancelled);
        Assert.Equal(["0", "1", "2", "3", "4", "last"], _second.Cancelled);
    }

    [Fact]
    public async Task Only_the_prefix_decides_who_gets_a_hint()
    {
        var jobs = new ConcurrentQueue<string>();
        var access = new ConcurrentQueue<string>();
        using (_second.Signal.Subscribe(Hints.Job, jobs.Enqueue))
        using (_second.Signal.Subscribe(Hints.Access, access.Enqueue))
        {
            _first.Signal.Ring(Hints.Access + "site/main/customers");
            _first.Signal.Ring(Hints.Job);
            _first.Signal.Ring(Hints.Event);
            _first.Signal.Ring(Hints.Cancel + "1");
            await _second.WaitForAsync(Hints.Cancel + "1");
            await Eventually.TrueAsync(() => jobs.Count + access.Count == 2);
        }

        Assert.Equal([""], jobs);
        Assert.Equal(["site/main/customers"], access);

        _first.Signal.Ring(Hints.Job);
        _first.Signal.Ring(Hints.Cancel + "2");
        await _second.WaitForAsync(Hints.Cancel + "2");
        Assert.Single(jobs);
    }

    [Fact]
    public async Task Nearly_every_hint_reaches_another_instance_within_a_second()
    {
        var times = new List<TimeSpan>();
        for (var i = 0; i < 100; i++)
        {
            var arrived = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = _second.Signal.Subscribe(Hints.Access + i, _ => arrived.TrySetResult(TimeProvider.System.GetTimestamp()));
            var started = TimeProvider.System.GetTimestamp();
            _first.Signal.Ring(Hints.Access + i);
            times.Add(TimeProvider.System.GetElapsedTime(started, await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Token)));
        }

        Assert.True(times.Order().ElementAt(94) < TimeSpan.FromSeconds(1), $"95 of 100 took up to {times.Order().ElementAt(94)}.");
    }

    [Fact]
    public async Task Many_hints_leave_in_few_transactions()
    {
        await using var listener = new NpgsqlConnection(_connection + ";Pooling=false");
        var received = new List<string>();
        listener.Notification += (_, notification) => received.Add(notification.Payload);
        await listener.OpenAsync(Token);
        await using (var listen = new NpgsqlCommand("LISTEN portaqor", listener)) await listen.ExecuteNonQueryAsync(Token);

        // Busy loops can occupy every worker, leaving the sender no chance to run until the producers stop.
        // Keep four producers active in bursts and witness two batches while they are still ringing.
        const int burst = 512;
        var sent = ObserveBatchesAsync();
        var watch = Stopwatch.StartNew();
        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            var count = 0;
            do
            {
                for (var i = 0; i < burst; i++) _first.Signal.Ring(Hints.Job);
                count += burst;
                await Task.Delay(2, Token);
            }
            while (watch.ElapsedMilliseconds < 500 || !sent.IsCompleted);
            return count;
        }));
        await sent;
        watch.Stop();
        await _first.Signal.DisposeAsync();

        while (await listener.WaitAsync(500, Token)) { }
        TestContext.Current.TestOutputHelper!.WriteLine($"{counts.Sum()} hints in {watch.ElapsedMilliseconds} ms, received: {received.Count}.");
        // At most one in 20 ms, plus the first and the final drain. Idle time waiting for the listener does not count.
        Assert.InRange(received.Count, 2, (int)(watch.ElapsedMilliseconds / 20) + 2);
        Assert.All(received, hint => Assert.Equal(Hints.Job, hint));

        async Task ObserveBatchesAsync()
        {
            while (received.Count < 2) Assert.True(await listener.WaitAsync(10_000, Token), "No further batch arrived while producers were active.");
        }
    }

    [Fact]
    public async Task A_lost_listener_comes_back_and_says_so()
    {
        Assert.Equal(1, _second.Connects);
        var server = await postgres.ServerAsync();

        Assert.True(await server.TerminateConnectionsAsync(new NpgsqlConnectionStringBuilder(_connection).Database, "Portaqor listener") >= 2);

        await Eventually.TrueAsync(() => _second.Connects == 2);
        _first.Signal.Ring(Hints.Cancel + "after");
        await _second.WaitForAsync(Hints.Cancel + "after");
    }

    [Fact]
    public async Task After_each_burst_a_single_connection_is_available_to_callers_again()
    {
        using var test = new TestDatabase(new NpgsqlConnectionStringBuilder(_connection) { MaxPoolSize = 1, Timeout = 2 }.ConnectionString);
        await using var signal = new ChangeSignal(test.Database, NullLogger<ChangeSignal>.Instance);
        foreach (var hint in new[] { Hints.Cancel + "first", Hints.Cancel + "next" })
        {
            signal.Ring(hint);
            await _second.WaitForAsync(hint);
            await using var connection = await test.Database.OpenAsync(Token);
            Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        }
    }

    [Fact]
    public async Task A_broken_doorbell_is_replaced_and_its_hints_are_sent_again()
    {
        _first.Signal.Ring(Hints.Cancel + "before");
        await _second.WaitForAsync(Hints.Cancel + "before");
        var server = await postgres.ServerAsync();
        await server.TerminateConnectionsAsync(new NpgsqlConnectionStringBuilder(_connection).Database, "Portaqor");

        _first.Signal.Ring(Hints.Cancel + "after");

        await _second.WaitForAsync(Hints.Cancel + "after");
    }

    [Fact]
    public async Task Whoever_subscribes_late_also_hears_of_the_connect()
    {
        var connects = 0;

        using var subscription = _first.Signal.Subscribe(Hints.Access, _ => { }, () => Interlocked.Increment(ref connects));

        await Eventually.TrueAsync(() => connects == 1);
    }

    [Fact]
    public async Task A_receiver_that_throws_does_not_disturb_the_others()
    {
        using var bad = _second.Signal.Subscribe(Hints.Cancel, _ => throw new InvalidOperationException("bad"));

        _first.Signal.Ring(Hints.Cancel + "1");
        _second.Signal.Ring(Hints.Cancel + "2");

        await _second.WaitForAsync(Hints.Cancel + "1");
        await _second.WaitForAsync(Hints.Cancel + "2");
    }

    [Fact]
    public async Task Without_a_database_the_own_instance_is_still_woken()
    {
        using var gone = new TestDatabase($"Host=127.0.0.1;Port={FreePort.Next()};Username=x;Timeout=1");
        await using var signal = new ChangeSignal(gone.Database, NullLogger<ChangeSignal>.Instance);
        var received = new ConcurrentQueue<string>();
        using var subscription = signal.Subscribe(Hints.Cancel, received.Enqueue);

        signal.Ring(Hints.Cancel + "1");
        signal.Ring(Hints.Cancel + "2");

        await Eventually.TrueAsync(() => received.Count == 2);
        Assert.Equal(["1", "2"], received);
    }

    [Fact]
    public async Task The_listener_uses_the_direct_connection()
    {
        // The pooler of this test accepts nothing, so only the direct connection can bring a hint.
        using var test = new TestDatabase($"Host=127.0.0.1;Port={FreePort.Next()};Username=x;Timeout=1", ("Portaqor:Database:DirectConnectionString", _connection));
        await using var peer = await Peer.StartAsync(test);

        _first.Signal.Ring(Hints.Cancel + "direct");

        await peer.WaitForAsync(Hints.Cancel + "direct");
    }

    /// <summary>What one instance has of this.</summary>
    private sealed class Peer : IAsyncDisposable
    {
        private readonly TestDatabase _database;
        private readonly ChangeListener _listener;
        private int _connects;

        private Peer(TestDatabase database)
        {
            _database = database;
            Signal = new ChangeSignal(database.Database, NullLogger<ChangeSignal>.Instance);
            Signal.Subscribe(Hints.Cancel, Cancelled.Enqueue, () => Interlocked.Increment(ref _connects));
            var startup = new StartupState();
            startup.Complete([]);
            _listener = new ChangeListener(database.Database, Signal, startup, TimeProvider.System, NullLogger<ChangeListener>.Instance);
        }

        public ChangeSignal Signal { get; }

        public ConcurrentQueue<string> Cancelled { get; } = new();

        public int Connects => Volatile.Read(ref _connects);

        public static Task<Peer> StartAsync(string connection) => StartAsync(new TestDatabase(connection));

        public static async Task<Peer> StartAsync(TestDatabase database)
        {
            var peer = new Peer(database);
            await peer._listener.StartAsync(Token);
            await Eventually.TrueAsync(() => peer.Connects > 0);
            return peer;
        }

        public Task WaitForAsync(string hint) =>
            Eventually.TrueAsync(() => Cancelled.Contains(hint[Hints.Cancel.Length..]), what: hint);

        public async ValueTask DisposeAsync()
        {
            await _listener.StopAsync(CancellationToken.None);
            _listener.Dispose();
            await Signal.DisposeAsync();
            _database.Dispose();
        }
    }
}
