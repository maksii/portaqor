using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.Tests.Storage;

/// <summary>No failure of any kind ends a sender or a loop that runs beside the calls for good.</summary>
public sealed class BackgroundLoopTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Joining_during_a_pending_connection_resets_each_active_cache_once_per_connection()
    {
        await using var signal = new ChangeSignal(new FailingDatabase(), NullLogger<ChangeSignal>.Instance);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var early = 0;
        var late = 0;
        var removed = 0;
        IDisposable? joined = null;
        using var first = signal.Subscribe("begin", _ =>
        {
            // Only one callback runs at a time. Both connections stay queued until we return.
            using var leaving = signal.Subscribe("before", _ => { }, () => removed++);
            signal.SetConnected(true);
            joined = signal.Subscribe("late", _ => { }, () => late++);
            using var temporary = signal.Subscribe("after", _ => { }, () => removed++);
            signal.SetConnected(false);
            signal.SetConnected(true);
            signal.Receive("end", 1);
        }, () => early++);
        using var last = signal.Subscribe("end", _ => delivered.TrySetResult());
        signal.Receive("begin", 1);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        joined?.Dispose();
        Assert.Equal((2, 2, 0), (early, late, removed));
    }

    [Fact]
    public async Task Hints_are_sent_again_after_any_failure()
    {
        // What a connection does that Npgsql's own keepalive found broken, and what nobody foresaw.
        var database = new FailingDatabase(() => new NpgsqlConnection("Host=localhost"), () => throw new InvalidCastException("Unforeseen."));
        await using var signal = new ChangeSignal(database, NullLogger<ChangeSignal>.Instance);

        for (var round = 1; round <= 3; round++)
        {
            signal.Ring($"test:{round}");
            await Eventually.TrueAsync(() => database.Opened >= round, what: "another connection");
        }
    }

    [Fact]
    public async Task The_row_of_an_instance_is_written_again_after_a_cancellation_of_somebody_else()
    {
        var database = new FailingDatabase(() => throw new OperationCanceledException("Not the stop of the service."));
        var model = TestModel.Create();
        var time = new FakeTimeProvider();
        var startup = new StartupState();
        startup.Complete([]);
        await using var services = new ServiceCollection().AddSingleton(model.Require().Registrations).BuildServiceProvider();
        using var service = new InstanceService(database, new Instance(model.Settings), model.Settings, startup, services, time, NullLogger<InstanceService>.Instance);

        await service.StartAsync(Token);
        await Eventually.PassesAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(15));
            Assert.True(database.Opened >= 3, $"{database.Opened} attempts.");
            return Task.CompletedTask;
        });
        await service.StopAsync(Token);
    }

    /// <summary>Takes the next of these for each connection, and the last one for all further.</summary>
    private sealed class FailingDatabase(params Func<NpgsqlConnection>[] connections) : IDatabase
    {
        private int _opened;

        public int Opened => Volatile.Read(ref _opened);

        public NpgsqlDataSource Source => throw new NotSupportedException();

        public NpgsqlDataSource Unprepared => throw new NotSupportedException();

        public bool IsAvailable => true;

        public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
        {
            var next = Math.Min(Interlocked.Increment(ref _opened), connections.Length) - 1;
            return ValueTask.FromResult(connections[next]());
        }
    }
}
