using Npgsql;
using NpgsqlTypes;
using Portaqor.Storage;

namespace Portaqor.Pipeline;

/// <summary>
/// Counts public calls for all instances together, in PostgreSQL. Singleton, safe for concurrent use. Calls that arrive while a statement is
/// running are counted together by the next one, so an attack costs one connection and not one for each call.
/// </summary>
internal sealed class SharedCounters(IDatabase database)
{
    private const string Hit =
        """
        WITH hit AS (
            INSERT INTO portaqor.counter AS c (key_hash, window_start, hits, expires_at)
            SELECT x.k, date_bin(make_interval(secs => x.w), now(), 'epoch'), x.n, now() + make_interval(secs => 2 * x.w)
              FROM unnest($1::bytea[], $2::int[], $3::int[]) AS x (k, w, n)
             ORDER BY x.k
            ON CONFLICT (key_hash, window_start) DO UPDATE SET hits = c.hits + excluded.hits
         RETURNING key_hash, window_start, hits
        )
        SELECT x.i, h.hits, coalesce(p.hits, 0) AS previous,
               extract(epoch FROM now() - h.window_start)::float8 / x.w AS elapsed
          FROM hit h
          JOIN unnest($1::bytea[], $2::int[]) WITH ORDINALITY AS x (k, w, i) ON x.k = h.key_hash
          LEFT JOIN portaqor.counter p
            ON p.key_hash = h.key_hash AND p.window_start = h.window_start - make_interval(secs => x.w)
        """;

    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private Dictionary<Key, Count> _next = [];
    private bool _running;

    /// <summary>
    /// Counts a call, also when it is refused. Null when it is allowed, else the time after which the next one can be. Throws
    /// <see cref="ErrorCode.Unavailable"/> when PostgreSQL cannot count: then nobody knows, so the call must not go on.
    /// </summary>
    /// <param name="key">SHA-256 of everything that is counted together.</param>
    /// <param name="window">Whole seconds.</param>
    /// <param name="limit">Calls in one window.</param>
    /// <param name="cancellationToken">Ends waiting. The call can count anyway.</param>
    public async Task<TimeSpan?> HitAsync(byte[] key, TimeSpan window, int limit, CancellationToken cancellationToken)
    {
        // Known to be away: an answer at once instead of a queue of waiting calls.
        if (!database.IsAvailable) throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot be reached, so public calls cannot be counted.");
        Count count;
        int place;
        lock (_lock)
        {
            var name = new Key(Convert.ToHexString(key), (int)window.TotalSeconds);
            if (!_next.TryGetValue(name, out count!)) _next.Add(name, count = new Count(key, name.Window));
            place = ++count.Hits;
            if (!_running)
            {
                _running = true;
                _ = Task.Run(SendAllAsync, CancellationToken.None);
            }
        }

        var (hits, previous, elapsed) = await count.Answer.Task.WaitAsync(cancellationToken);
        // Those that were counted together get the numbers in their order.
        var own = hits - count.Hits + place;
        return SlidingWindow.Estimate(own, previous, elapsed) <= limit ? null : SlidingWindow.Pause(hits, previous, elapsed, limit, window);
    }

    private async Task SendAllAsync()
    {
        while (true)
        {
            Dictionary<Key, Count> counts;
            lock (_lock)
            {
                if (_next.Count == 0)
                {
                    _running = false;
                    return;
                }

                (counts, _next) = (_next, []);
            }

            try
            {
                await SendAsync([.. counts.Values]);
            }
            catch (Exception exception)
            {
                var error = exception is PortaqorException or OperationCanceledException || !DatabaseErrors.TryTranslate(exception, out var translated) ? exception : translated;
                if (error is OperationCanceledException) error = new PortaqorException(ErrorCode.Unavailable, "PostgreSQL did not count public calls in time.", exception);
                foreach (var count in counts.Values) count.Answer.TrySetException(error);
            }
        }
    }

    private async Task SendAsync(Count[] counts)
    {
        using var limit = new CancellationTokenSource(MaxWait);
        await using var connection = await database.OpenAsync(limit.Token);
        await using var command = new NpgsqlCommand(Hit, connection)
        {
            Parameters =
            {
                new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = Array.ConvertAll(counts, count => count.Key) },
                new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = Array.ConvertAll(counts, count => count.Window) },
                new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer, Value = Array.ConvertAll(counts, count => count.Hits) },
            },
        };
        await using var reader = await command.ExecuteReaderAsync(limit.Token);
        while (await reader.ReadAsync(limit.Token)) counts[reader.GetInt64(0) - 1].Answer.TrySetResult((reader.GetInt32(1), reader.GetInt32(2), reader.GetDouble(3)));
    }

    private readonly record struct Key(string Hash, int Window);

    private sealed class Count(byte[] key, int window)
    {
        public byte[] Key { get; } = key;

        public int Window { get; } = window;

        /// <summary>Changes only while it waits to be sent.</summary>
        public int Hits { get; set; }

        public TaskCompletionSource<(int Hits, int Previous, double Elapsed)> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
