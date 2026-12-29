using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>
/// One cleanup task of the application. The lock prevents overlap. The shared clock prevents two staggered instances from running
/// even a very short callback twice per interval.
/// </summary>
internal sealed class HostRetention(
    string name, TimeSpan every, Func<IServiceProvider, CancellationToken, Task<bool>> runBatchAsync,
    IServiceScopeFactory scopes, PostgresDatabase database) : IRetentionTask
{
    // A session lock on a dedicated connection. No pooled connection or open transaction waits for the application's own database work.
    private const string Elect = "SELECT pg_try_advisory_lock(hashtextextended('host-retention/' || $1::text, 0))";
    private const string Remaining = "SELECT $2::interval - (clock_timestamp() - finished_at) FROM portaqor.host_retention WHERE name = $1";
    private const string Finish = """
        INSERT INTO portaqor.host_retention (name, finished_at) VALUES ($1, clock_timestamp())
        ON CONFLICT (name) DO UPDATE SET finished_at = excluded.finished_at
        """;

    private TimeSpan? _remaining;

    public string Name => name;

    // Application tasks use a separate lock space from the numbered locks of built-in tasks.
    public int Lock => 0;

    public TimeSpan Every => every;

    /// <summary>Wake up when the shared interval ends. Long intervals exceed the range of a single timer.</summary>
    public TimeSpan Delay(TimeSpan next)
    {
        var delay = _remaining ?? next;
        _remaining = null;
        return TimeSpan.FromTicks(Math.Clamp(delay.Ticks, TimeSpan.TicksPerMillisecond, TimeSpan.FromDays(49).Ticks));
    }

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenDirectAsync("retention", 5, cancellationToken);
        await using var elect = Command(Elect);
        if (await elect.ExecuteScalarAsync(cancellationToken) is not true) return false;
        // A separate statement sees even a round that committed while the lock was being taken.
        await using var left = Command(Remaining);
        left.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = Every });
        if (await left.ExecuteScalarAsync(cancellationToken) is TimeSpan remaining && remaining > TimeSpan.Zero)
        {
            _remaining = remaining;
            return false;
        }

        using var batch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var done = new CancellationTokenSource();
        var watching = WatchLockAsync();
        var full = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            full = await runBatchAsync(scope.ServiceProvider, batch.Token);
            batch.Token.ThrowIfCancellationRequested();
            return full;
        }
        finally
        {
            await done.CancelAsync();
            await watching;
            // A failure ends this round too. On shutdown leave unfinished work available for another instance.
            if (!full && !batch.IsCancellationRequested)
            {
                await using var finish = Command(Finish);
                await finish.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // Losing this session releases the lock, so another instance may already be taking over.
        async Task WatchLockAsync()
        {
            try
            {
                while (true) await connection.WaitAsync(done.Token);
            }
            catch (OperationCanceledException) when (done.IsCancellationRequested) { }
            catch (Exception)
            {
                await batch.CancelAsync();
            }
        }

        NpgsqlCommand Command(string sql) => new(sql, connection) { Parameters = { new NpgsqlParameter<string> { TypedValue = Name } } };
    }
}
