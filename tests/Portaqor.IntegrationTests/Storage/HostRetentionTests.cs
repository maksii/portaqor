using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class HostRetentionTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_instance_at_a_time_per_name_and_one_clock_for_the_whole_deployment()
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentQueue<Batch>();
        var interval = TimeSpan.FromHours(2);
        var options = new ProductOptions { Without = [typeof(RetentionRunner)] };
        await using var first = await Product.StartAsync(postgres, p =>
        {
            p.Services.AddScoped<Batch>();
            p.Retention("locks", interval, async (services, token) =>
            {
                calls.Enqueue(services.GetRequiredService<Batch>());
                if (!inside.TrySetResult()) return false;
                await release.Task.WaitAsync(token);
                return true;
            });
            p.Retention("other", interval, (_, _) => Task.FromResult(true));
        }, options);
        await using var second = await first.StartAnotherAsync();
        var running = RunAsync(first);
        try
        {
            await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.False(await RunAsync(second).WaitAsync(TimeSpan.FromSeconds(5), Token));
            Assert.True(await RunAsync(second, "other"));
            Assert.False(Assert.Single(calls).Disposed);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True(await running);
        Assert.True(Assert.Single(calls).Disposed);
        // A full batch leaves work immediately available to either instance.
        Assert.False(await RunAsync(second));
        Assert.Equal(2, calls.Distinct().Count());
        Assert.All(calls, batch => Assert.True(batch.Disposed));

        // A completed round holds back the other instance even if its own timer fires.
        Assert.False(await RunAsync(first));
        Assert.Equal(2, calls.Count);
        using var database = new TestDatabase(first.Database);
        await database.ExecuteAsync("UPDATE portaqor.host_retention SET finished_at = now() - interval '3 hours' WHERE name = 'locks'");
        Assert.False(await RunAsync(first));
        Assert.Equal(3, calls.Count);

        static Task<bool> RunAsync(Product on, string name = "locks") =>
            on.Services.GetServices<IRetentionTask>().Single(task => task.Name == name).RunBatchAsync(Token);
    }

    [Fact]
    public async Task Losing_the_connection_that_holds_the_lock_cancels_the_batch()
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var product = await Product.StartAsync(postgres, p =>
            p.Retention("locks", TimeSpan.FromMinutes(1), async (_, token) =>
            {
                if (!entered.TrySetResult(token)) return false;
                await Task.Delay(Timeout.Infinite, token);
                return false;
            }), new() { Without = [typeof(RetentionRunner)] });
        await using var other = await product.StartAnotherAsync();
        using var database = new TestDatabase(product.Database);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = Cleanup(product).RunBatchAsync(stop.Token);
        try
        {
            var batch = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.True(Assert.IsType<bool>(await database.ScalarAsync("""
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                 WHERE datname = current_database() AND application_name LIKE '% retention'
                """)));
            await Eventually.TrueAsync(() => batch.IsCancellationRequested, what: "the leader to notice the lost lock");
            Assert.False(stop.IsCancellationRequested);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.False(await Cleanup(other).RunBatchAsync(Token));
            Assert.Equal(1L, await database.ScalarAsync("SELECT count(*) FROM portaqor.host_retention"));
        }
        finally
        {
            await stop.CancelAsync();
        }

        static IRetentionTask Cleanup(Product on) => on.Services.GetServices<IRetentionTask>().Single(task => task.Name == "locks");
    }

    [Fact]
    public async Task A_failing_callback_is_logged_retried_and_does_not_stop_cleanup_or_shutdown()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var every = TimeSpan.FromSeconds(1);
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Retention("expire.locks", every, (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new PortaqorException(ErrorCode.Unavailable, "sensitive details");
            });
            p.Retention("blocked", every, async (_, token) =>
            {
                entered.TrySetResult();
                using var registration = token.Register(() => stopped.TrySetResult());
                await Task.Delay(Timeout.Infinite, token);
                return false;
            });
        });
        using var database = new TestDatabase(product.Database);
        await database.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, state, finished_at, reference)
            VALUES (gen_random_uuid(), 'main', 'customers', 'import', 1, 'visitor', 'succeeded', now() - interval '1 year', 'AAAA-0001')
            """);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await Eventually.TrueAsync(() => Volatile.Read(ref attempts) >= 2);
        Assert.Contains("expire.locks could not be deleted: PortaqorException", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive details", product.Logs.ToString(), StringComparison.Ordinal);
        await Eventually.TrueAsync(async () => await database.ScalarAsync("SELECT count(*) FROM portaqor.job") is 0L, TimeSpan.FromSeconds(30));
        await product.StopAsync();
        Assert.True(stopped.Task.IsCompletedSuccessfully);
        Assert.DoesNotContain("blocked could not be deleted", product.Logs.ToString(), StringComparison.Ordinal);
    }

    private sealed class Batch : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
