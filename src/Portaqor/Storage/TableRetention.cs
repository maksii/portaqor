using Npgsql;
using Portaqor.Configuration;

namespace Portaqor.Storage;

/// <summary>Deletes the old rows of one table. The other tables empty themselves in the modules Echo and Files.</summary>
internal sealed class TableRetention(IDatabase database, RetentionSettings settings, RetentionTable table) : IRetentionTask
{
    private const int Rows = 1000;

    // The first number is the lock. It stays as it is for ever, because two versions run side by side during an upgrade.
    public static IReadOnlyList<RetentionTable> Tables { get; } =
    [
        // The end hook and the notice still need the job, its steps and its timeline. Look up only work on this job in job_ends.
        new(10, "job", "finished_at", TimeSpan.FromSeconds(10), settings => settings.Jobs,
            "(SELECT false FROM portaqor.job e WHERE e.ends = t.id AND e.finished_at IS NULL LIMIT 1) IS NOT FALSE"),
        // Retention can be shorter than a call. Its claim and audit intention must survive until it can finish.
        new(11, "request_key", "created_at", TimeSpan.FromSeconds(10), settings => settings.RequestKeys, "(t.state <> 'started' OR t.deadline_at <= now())"),
        new(12, "incoming_event", "received_at", TimeSpan.FromMinutes(1), settings => settings.EventKeys),
        // The job reads the row on every try: one that is deleted earlier is a webhook that is never sent.
        new(13, "webhook_delivery", "created_at", TimeSpan.FromMinutes(1), settings => settings.Deliveries,
            // Not NOT EXISTS: PostgreSQL would read the whole job table for it, for every batch.
            "(SELECT j.finished_at IS NOT NULL FROM portaqor.job j WHERE j.id = t.job_id) IS NOT FALSE"),
        new(14, "request_problem", "at", TimeSpan.FromMinutes(1), settings => settings.Problems),
        new(15, "log_entry", "at", TimeSpan.FromMinutes(1), settings => settings.Logs),
        new(16, "refusal_count", "hour", TimeSpan.FromHours(1), settings => settings.RefusalCounts),
        new(17, "schedule_run", "decided_at", TimeSpan.FromHours(1), settings => settings.ScheduleRuns),
        new(18, "audit_entry", "intended_at", TimeSpan.FromMinutes(1), settings => settings.Audit, "(t.outcome IS NOT NULL OR t.due_at <= now())"),
        new(19, "counter", "expires_at", TimeSpan.FromMinutes(1), _ => TimeSpan.Zero),
        new(20, "log_switch", "expires_at", TimeSpan.FromMinutes(1), _ => TimeSpan.Zero),
        new(21, "staff_session", "expires_at", TimeSpan.FromMinutes(1), _ => TimeSpan.Zero),
        new(22, "instance", "seen_at", TimeSpan.FromHours(1), _ => TimeSpan.FromDays(1)),
        // Only those of operations have a time.
        new(26, "exclusive_lock", "until", TimeSpan.FromMinutes(1), _ => TimeSpan.FromMinutes(1)),
        // Scopes that announce changes have their own task, which must see a lease that ran out before this one takes it.
        new(25, "live_presence", "expires_at", TimeSpan.FromSeconds(10), _ => TimeSpan.FromMinutes(1)),
        new(29, "live_presence_detail", "expires_at", TimeSpan.FromSeconds(10), _ => TimeSpan.FromMinutes(1)),
    ];

    // A Dataverse contact change also names the contact in the job input. If its event key expires first,
    // keep the relationship for contact export and erasure, including jobs queued by earlier releases.
    private const string ExpireEvents = """
        WITH expired AS MATERIALIZED (
            SELECT ctid, environment, site, job_id, contact_id FROM portaqor.incoming_event
             WHERE received_at < now() - $1 ORDER BY received_at LIMIT $2 FOR UPDATE SKIP LOCKED
        ), linked AS (
            UPDATE portaqor.job j SET record_table = 'contact', record_id = e.contact_id
              FROM expired e
             WHERE e.contact_id IS NOT NULL AND j.id = e.job_id AND j.environment = e.environment AND j.site = e.site
               AND j.record_table IS NULL AND j.originator_kind = 'system' AND starts_with(j.job_type, 'hook:')
        )
        DELETE FROM portaqor.incoming_event WHERE ctid = ANY (ARRAY(SELECT ctid FROM expired))
        """;

    // Clear just the optional body. Reusing the key still checks the content and cannot run the write again.
    private const string ClearResults = """
        UPDATE portaqor.request_key SET result = NULL, result_until = NULL WHERE ctid = ANY (ARRAY(
            SELECT ctid FROM portaqor.request_key WHERE result_until <= now()
             ORDER BY result_until LIMIT 1000 FOR UPDATE SKIP LOCKED))
        """;

    private readonly string _delete = table.Name == "incoming_event" ? ExpireEvents : $"""
        DELETE FROM portaqor.{table.Name} WHERE ctid = ANY (ARRAY(
            SELECT ctid FROM portaqor.{table.Name} t WHERE t.{table.Column} < now() - $1 AND {table.OnlyIf} ORDER BY t.{table.Column} LIMIT $2 FOR UPDATE SKIP LOCKED))
        """;

    /// <summary>One batch. $1 the age, $2 the most rows.</summary>
    public string Statement => _delete;

    public string Name => table.Name;

    public int Lock => table.Lock;

    public TimeSpan Every => table.Every;

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                AdvisoryLocks.Elect(table.Lock),
                new NpgsqlBatchCommand(_delete)
                {
                    Parameters = { new NpgsqlParameter<TimeSpan> { TypedValue = table.Age(settings) }, new NpgsqlParameter<int> { TypedValue = Rows } },
                },
            },
        };
        if (table.Name == "request_key") batch.BatchCommands.Add(new NpgsqlBatchCommand(ClearResults));
        var isElected = (bool)(await batch.ExecuteScalarAsync(cancellationToken))!;
        return isElected && (batch.BatchCommands[1].RecordsAffected == Rows
            || batch.BatchCommands.Count == 3 && batch.BatchCommands[2].RecordsAffected == Rows);
    }
}

/// <summary>A table whose rows go by age.</summary>
/// <param name="Lock">See <see cref="IRetentionTask.Lock"/>.</param>
/// <param name="Name">Of the table.</param>
/// <param name="Column">The time that counts.</param>
/// <param name="Every">Pause between two rounds.</param>
/// <param name="Age">How long a row stays.</param>
/// <param name="OnlyIf">SQL that must also hold for an old row <c>t</c> to go.</param>
internal sealed record RetentionTable(int Lock, string Name, string Column, TimeSpan Every, Func<RetentionSettings, TimeSpan> Age, string OnlyIf = "true");
