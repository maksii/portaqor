using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <summary>
/// Numbers that only the database knows, and the use of the limits of Dataverse. Every instance reports the same ones, so a dashboard takes the largest and not the sum.
/// </summary>
internal sealed partial class DatabaseMetrics(
    IDatabase database, IEnumerable<IDependencyHealth> dependencies, PortaqorSettings settings, StartupState startup, TimeProvider time,
    ILogger<DatabaseMetrics> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    private static readonly Series Queued = new("portaqor.jobs.queued", "{job}", "Waiting for a worker.");
    private static readonly Series Ready = new("portaqor.jobs.ready", "{job}", "Waiting for a worker, and could start now.");
    private static readonly Series OldestReady = new("portaqor.jobs.oldest_ready", "s", "How long the oldest job that could start now has waited.");
    private static readonly Series Active = new("portaqor.jobs.active", "{job}", "Running, or waiting for input.");
    private static readonly Series Usage = new("portaqor.dependency.usage", "1", "What a dependency reports, such as remaining requests of Dataverse.");
    private static readonly Series Files = new("portaqor.files.slots", "{file}", "Places for temporary files, used and in all.");
    private static readonly Series FileBytes = new("portaqor.files.size", "By", "Space that temporary files have reserved.");
    private static readonly Series Paused = new("portaqor.webhooks.paused", "{endpoint}", "Receivers of webhooks that fail for so long that nothing is sent to them.");
    private static readonly Series Instances = new("portaqor.instances", "{instance}", "Running instances.");
    private static readonly Series EventsWaiting = new("portaqor.events.oldest_waiting", "s", "How long an event has waited for an open transaction.");
    private static readonly Series OldestTransaction = new("portaqor.database.oldest_transaction", "s", "Length of the longest open transaction.");
    private static readonly Series Size = new("portaqor.database.size", "By", "Size of the database.");

    private static readonly Series[] FromDatabase = [Queued, Ready, OldestReady, Active, Files, FileBytes, Paused, Instances, EventsWaiting, OldestTransaction, Size];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        while (true)
        {
            try
            {
                if (Usage.IsEnabled) ReadUsage();
                // Without a listener nobody pays for the question.
                if (database.IsAvailable && Array.Exists(FromDatabase, series => series.IsEnabled)) await ReadAsync(stoppingToken);
            }
            catch (PortaqorException)
            {
                // The database is away. The gauges keep their last value, and its health is reported.
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, exception.GetType().Name, (exception as PostgresException)?.SqlState ?? "-");
            }

            await Task.Delay(Every, time, stoppingToken);
        }
    }

    private void ReadUsage()
    {
        var values = new Dictionary<Tags, double>();
        foreach (var dependency in dependencies)
        {
            foreach (var (name, value) in dependency.Usage)
            {
                var key = new Tags(("dependency", dependency.Name), ("name", name));
                values[key] = values.TryGetValue(key, out var other) ? Math.Max(other, value) : value;
            }
        }

        Usage.Set(values);
    }

    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("""
                    SELECT environment, site, job_type, count(*) AS queued,
                           count(*) FILTER (WHERE run_after <= now() AND (NOT $1 OR released)) AS ready,
                           coalesce(extract(epoch FROM now() - min(run_after) FILTER (WHERE run_after <= now() AND (NOT $1 OR released))), 0)::float8 AS oldest_ready
                      FROM portaqor.job WHERE state = 'queued' GROUP BY 1, 2, 3 ORDER BY 1, 2, 3
                    """) { Parameters = { new NpgsqlParameter<bool> { TypedValue = settings.Paused } } },
                new NpgsqlBatchCommand("""
                    SELECT environment, site, state, count(*) AS jobs
                      FROM (SELECT environment, site, state FROM portaqor.job WHERE state = 'running'
                            UNION ALL
                            SELECT environment, site, state FROM portaqor.job WHERE state = 'waiting') j GROUP BY 1, 2, 3 ORDER BY 1, 2, 3
                    """),
                new NpgsqlBatchCommand("""
                    SELECT (SELECT count(file_id) FROM portaqor.temporary_file_slot) AS file_slots_used,
                           (SELECT count(*) FROM portaqor.temporary_file_slot) AS file_slots,
                           (SELECT coalesce(sum(reserved_bytes), 0)::bigint FROM portaqor.temporary_file) AS file_bytes,
                           (SELECT count(*) FROM portaqor.instance WHERE stopped_at IS NULL AND seen_at > now() - interval '1 minute') AS instances,
                           coalesce(extract(epoch FROM clock_timestamp() - (SELECT created_at FROM portaqor.event
                             WHERE tx >= (SELECT pg_snapshot_xmin(pg_current_snapshot())) ORDER BY tx, seq LIMIT 1)), 0)::float8 AS events_waiting,
                           coalesce(extract(epoch FROM (SELECT max(clock_timestamp() - xact_start) FROM pg_stat_activity
                             WHERE backend_type = 'client backend' AND pid <> pg_backend_pid())), 0)::float8 AS oldest_transaction,
                           pg_database_size(current_database()) AS database_bytes
                    """),
                new NpgsqlBatchCommand("""
                    SELECT environment, site, count(paused_at) AS webhook_endpoints_paused
                      FROM portaqor.webhook_endpoint GROUP BY 1, 2
                    """),
            },
        };
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var (queued, ready, oldest, active) = (new Dictionary<Tags, double>(), new Dictionary<Tags, double>(), new Dictionary<Tags, double>(), new Dictionary<Tags, double>());
        while (await reader.ReadAsync(cancellationToken))
        {
            var tags = new Tags(("environment", reader.GetString(0)), ("site", reader.GetString(1)), ("type", reader.GetString(2)));
            (queued[tags], ready[tags], oldest[tags]) = (reader.GetInt64(3), reader.GetInt64(4), reader.GetDouble(5));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            active[new Tags(("environment", reader.GetString(0)), ("site", reader.GetString(1)), ("state", reader.GetString(2)))] = reader.GetInt64(3);

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        Queued.Set(queued);
        Ready.Set(ready);
        OldestReady.Set(oldest);
        Active.Set(active);
        Files.Set(new Dictionary<Tags, double> { [new Tags(("kind", "used"))] = reader.GetInt64(0), [new Tags(("kind", "all"))] = reader.GetInt64(1) });
        FileBytes.Set(reader.GetInt64(2));
        Instances.Set(reader.GetInt64(3));
        EventsWaiting.Set(reader.GetDouble(4));
        OldestTransaction.Set(reader.GetDouble(5));
        Size.Set(reader.GetInt64(6));

        await reader.NextResultAsync(cancellationToken);
        var paused = new Dictionary<Tags, double>();
        while (await reader.ReadAsync(cancellationToken))
            paused[new Tags(("environment", reader.GetString(0)), ("site", reader.GetString(1)))] = reader.GetInt64(2);
        Paused.Set(paused);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The metrics of the database could not be read: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string error, string? state);

    /// <summary>One gauge. A combination of tags that is gone, such as a job type without waiting jobs, becomes 0 instead of keeping its last value.</summary>
    private sealed class Series(string name, string unit, string description)
    {
        private readonly Gauge<double> _gauge = Telemetry.Meter.CreateGauge<double>(name, unit, description);
        private HashSet<Tags> _reported = [];

        public bool IsEnabled => _gauge.Enabled;

        public void Set(double value) => _gauge.Record(value);

        public void Set(Dictionary<Tags, double> values)
        {
            // Two instances in one process, as in tests, share the gauges.
            lock (_gauge)
            {
                foreach (var gone in _reported.Where(tags => !values.ContainsKey(tags))) _gauge.Record(0, gone.List);
                foreach (var (tags, value) in values) _gauge.Record(value, tags.List);
                _reported = [.. values.Keys];
            }
        }
    }

    private sealed class Tags(params (string Name, string Value)[] tags) : IEquatable<Tags>
    {
        private readonly string _key = string.Join('\n', tags.Select(tag => tag.Value));

        public KeyValuePair<string, object?>[] List { get; } = [.. tags.Select(tag => KeyValuePair.Create(tag.Name, (object?)tag.Value))];

        public bool Equals(Tags? other) => other?._key == _key;

        public override bool Equals(object? obj) => Equals(obj as Tags);

        public override int GetHashCode() => _key.GetHashCode(StringComparison.Ordinal);
    }
}
