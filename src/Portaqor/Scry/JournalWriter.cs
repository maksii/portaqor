using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Calls;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <summary>Stores denied and failed requests, their log entries and those of jobs, and the counts of refused calls.</summary>
internal sealed partial class JournalWriter(
    JournalQueue queue, IDatabase database, IRedactor redactor, StartupState startup, TimeProvider time, ILogger<JournalWriter> logger) : BackgroundService
{
    private const int MostRows = 500;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RefusalPause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LastTime = TimeSpan.FromSeconds(5);

    private readonly List<RequestProblem> _problems = [];
    private readonly List<LogEntry> _entries = [];
    private long _refusalsStoredAt = time.GetTimestamp();
    private long _warnedAt;

    /// <summary>Every other module has stopped by then, because this one was started before them.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!startup.IsReady) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(LastTime);
        try
        {
            while (await StoreAsync(withRefusals: true, limit.Token)) { }
        }
        catch (Exception exception) when (exception is OperationCanceledException or PortaqorException or NpgsqlException)
        {
            LogLost(logger, _problems.Count + queue.Problems.Count, _entries.Count + queue.Entries.Count);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        while (true)
        {
            var isMore = false;
            try
            {
                isMore = await StoreAsync(time.GetElapsedTime(_refusalsStoredAt) >= RefusalPause, stoppingToken);
            }
            catch (PortaqorException)
            {
                // The database is away. What was taken is kept and tried again, and the queue drops its oldest entries.
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, exception.GetType().Name, (exception as PostgresException)?.SqlState ?? "-");
            }

            Warn();
            if (!isMore) await Task.Delay(Pause, time, stoppingToken);
        }
    }

    /// <summary>These errors are about one value, and not about the server.</summary>
    private static bool IsBadValue(PostgresException exception) => exception.SqlState[..2] is "22" or "23" or "54";

    private static NpgsqlParameter<T[]> Column<T>(NpgsqlDbType type, IEnumerable<T> values) =>
        new() { TypedValue = [.. values], NpgsqlDbType = NpgsqlDbType.Array | type };

    private static void Fill<T>(ChannelReader<T> from, List<T> to)
    {
        while (to.Count < MostRows && from.TryRead(out var item)) to.Add(item);
    }

    /// <summary>One batch of each kind.</summary>
    /// <returns>True when more is waiting.</returns>
    private async Task<bool> StoreAsync(bool withRefusals, CancellationToken cancellationToken)
    {
        Fill(queue.Problems, _problems);
        Fill(queue.Entries, _entries);
        // The log first: staff who find a problem by its reference must also find its log.
        await StoreAsync(_entries, "log_entry", InsertAsync, cancellationToken);
        await StoreAsync(_problems, "problem", InsertAsync, cancellationToken);
        if (withRefusals) await StoreRefusalsAsync(cancellationToken);
        return queue.Problems.Count + queue.Entries.Count > 0;
    }

    /// <summary>All at once. When PostgreSQL refuses a value, one by one, so that a bad entry cannot hide the others.</summary>
    private async Task StoreAsync<T>(List<T> rows, string kind, Func<IReadOnlyList<T>, CancellationToken, Task> insert, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        try
        {
            await insert(rows, cancellationToken);
        }
        catch (PostgresException exception) when (IsBadValue(exception))
        {
            while (rows.Count > 0)
            {
                try
                {
                    await insert([rows[0]], cancellationToken);
                }
                catch (PostgresException single) when (IsBadValue(single))
                {
                    queue.CountDropped(1, kind);
                }

                rows.RemoveAt(0);
            }
        }

        rows.Clear();
    }

    private async Task InsertAsync(IReadOnlyList<RequestProblem> rows, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, contact_id, originator_name, code, status, rule, reason,
                record_table, record_id, duration_ms, timing, reference, trace_id)
            SELECT id, now() - age, environment, site, operation, originator_kind, contact_id, originator_name, code, status, rule, reason,
                   record_table, record_id, duration_ms, timing, reference, trace_id
              FROM unnest($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18)
                AS r (id, age, environment, site, operation, originator_kind, contact_id, originator_name, code, status, rule, reason,
                      record_table, record_id, duration_ms, timing, reference, trace_id)
            ON CONFLICT (id) DO NOTHING
            """, connection)
        {
            Parameters =
            {
                Column(NpgsqlDbType.Uuid, rows.Select(row => row.Id)),
                Column(NpgsqlDbType.Interval, rows.Select(row => time.GetElapsedTime(row.At))),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Environment)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Site)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Operation)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.OriginatorKind)),
                Column(NpgsqlDbType.Uuid, rows.Select(row => row.ContactId)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.OriginatorName)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Code)),
                Column(NpgsqlDbType.Smallint, rows.Select(row => row.Status)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Rule)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Reason)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Record?.Table)),
                Column(NpgsqlDbType.Uuid, rows.Select(row => row.Record?.Id)),
                Column(NpgsqlDbType.Integer, rows.Select(row => row.DurationMs)),
                Column(NpgsqlDbType.Jsonb, rows.Select(row => row.Timing)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Reference)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.TraceId)),
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task InsertAsync(IReadOnlyList<LogEntry> rows, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO portaqor.log_entry (at, environment, site, contact_id, reference, job_id, attempt, level, category, event_id, message, exception, properties)
            SELECT now() - age, environment, site, contact_id, reference, job_id, attempt, level, category, event_id, message, exception,
                   jsonb_build_object('originator', originator, 'work', work)
              FROM unnest($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14) WITH ORDINALITY
                AS r (age, environment, site, contact_id, reference, job_id, attempt, level, category, event_id, message, exception, originator, work, number)
             ORDER BY number
            """, connection)
        {
            Parameters =
            {
                Column(NpgsqlDbType.Interval, rows.Select(row => time.GetElapsedTime(row.At))),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Origin.Environment)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Origin.Site)),
                Column(NpgsqlDbType.Uuid, rows.Select(row => row.Origin.Originator.ContactId)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Origin.Reference)),
                Column(NpgsqlDbType.Uuid, rows.Select(row => row.Origin.JobId)),
                Column(NpgsqlDbType.Integer, rows.Select(row => row.Origin.Attempt)),
                Column(NpgsqlDbType.Smallint, rows.Select(row => (short)row.Level)),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Category)),
                Column(NpgsqlDbType.Integer, rows.Select(row => row.EventId)),
                Column(NpgsqlDbType.Text, rows.Select(row => redactor.Redact(row.Message))),
                Column(NpgsqlDbType.Text, rows.Select(row => row.Exception is { } exception ? redactor.Describe(exception) : null)),
                Column(NpgsqlDbType.Text, rows.Select(row => OriginatorText.WithoutPerson(row.Origin.Originator))),
                Column(NpgsqlDbType.Text, rows.Select(row => redactor.Redact(row.Origin.Work))),
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task StoreRefusalsAsync(CancellationToken cancellationToken)
    {
        _refusalsStoredAt = time.GetTimestamp();
        var refusals = queue.TakeRefusals();
        if (refusals.Count == 0) return;
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                INSERT INTO portaqor.refusal_count AS c (hour, environment, site, reason, calls)
                SELECT date_trunc('hour', now(), 'UTC'), x.environment, x.site, x.reason, x.calls
                  FROM unnest($1::text[], $2::text[], $3::text[], $4::bigint[]) AS x (environment, site, reason, calls)
                 ORDER BY x.environment, x.site, x.reason
                ON CONFLICT (hour, environment, site, reason) DO UPDATE SET calls = c.calls + excluded.calls
                """, connection)
            {
                Parameters =
                {
                    Column(NpgsqlDbType.Text, refusals.Select(entry => entry.Key.Environment)),
                    Column(NpgsqlDbType.Text, refusals.Select(entry => entry.Key.Site)),
                    Column(NpgsqlDbType.Text, refusals.Select(entry => entry.Key.Reason)),
                    Column(NpgsqlDbType.Bigint, refusals.Select(entry => entry.Calls)),
                },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception)
        {
            foreach (var (key, calls) in refusals) queue.AddRefusals(key.Environment, key.Site, key.Reason, calls);
            throw;
        }
    }

    /// <summary>At most once a minute.</summary>
    private void Warn()
    {
        if (_warnedAt != 0 && time.GetElapsedTime(_warnedAt) < TimeSpan.FromMinutes(1)) return;
        if (queue.TakeDropped() is not (> 0 and var dropped)) return;
        _warnedAt = time.GetTimestamp();
        LogDropped(logger, dropped);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Entries for the staff page could not be stored: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string error, string? state);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} entries for the staff page were lost, because PostgreSQL was too slow or refused them.")]
    private static partial void LogDropped(ILogger logger, long count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The service stops before {Problems} requests and {Entries} log entries for the staff page were stored.")]
    private static partial void LogLost(ILogger logger, int problems, int entries);
}
