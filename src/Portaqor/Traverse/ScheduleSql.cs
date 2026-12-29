namespace Portaqor.Traverse;

/// <summary>The statements for schedules.</summary>
internal static class ScheduleSql
{
    /// <summary>
    /// $1 environments, $2 sites, $3 names, $4 hashes of the definitions, $5 cron, $6 time zones, $7 next time after now, $8 next time after 5 minutes ago.
    /// Returns the schedules that this instance may run. During an upgrade one definition is active: the new one takes over when no instance with the old
    /// one was seen for 2 minutes.
    /// </summary>
    public const string Register = """
        INSERT INTO portaqor.schedule AS s (environment, site, name, definition_hash, cron, time_zone, next_due_at)
        SELECT x.environment, x.site, x.name, x.hash, x.cron, x.zone, x.next_new
          FROM unnest($1::text[], $2::text[], $3::text[], $4::bytea[], $5::text[], $6::text[], $7::timestamptz[])
            AS x (environment, site, name, hash, cron, zone, next_new)
         ORDER BY 1, 2, 3
        ON CONFLICT (environment, site, name) DO UPDATE
           SET definition_seen_at = now(), definition_hash = excluded.definition_hash, cron = excluded.cron, time_zone = excluded.time_zone,
               next_due_at = CASE WHEN s.cron = excluded.cron AND s.time_zone = excluded.time_zone THEN s.next_due_at
                                  ELSE ($8::timestamptz[])[array_position($3::text[], excluded.name)] END
         WHERE s.definition_hash = excluded.definition_hash OR s.definition_seen_at < now() - interval '2 minutes'
        RETURNING name, next_due_at
        """;

    /// <summary>$1 environment, $2 site, $3 name. Simultaneous runs wait here. Only the statement after it then sees whether the job of the other one still runs.</summary>
    public const string Lock = """
        SELECT 1 FROM portaqor.schedule WHERE environment = $1 AND site = $2 AND name = $3 FOR NO KEY UPDATE
        """;

    /// <summary>
    /// $1 environment, $2 site, $3 name, $4 hash, $5 due time that was read, $6 newest due time, $7 next, $8 deadline (null for RunOnce), $9 job, $10 earlier due times, $11 type,
    /// $12 version, $13 max failures, $14 reference, $15 context, $16 input, $17 record table, $18 record, $19 key of OneAtATime, $20 whether the type has it,
    /// $21 name and $22 hash of the lock from Exclusive, $23 whether the type has one, $24 whether the run is left out while other work has it. Each due time runs once: the update succeeds only
    /// while the old due time still stands, and the primary key of <c>schedule_run</c> holds even when the clock hour repeats.
    /// </summary>
    public const string Run = """
        WITH observed AS MATERIALIZED (
            SELECT clock_timestamp() AS moment
        ), timing AS (
            SELECT $8::timestamptz IS NULL OR moment <= $8 AS on_time
              FROM observed WHERE moment >= $6 AND ($7::timestamptz IS NULL OR moment < $7)
        ), moved AS (
            UPDATE portaqor.schedule s
               SET next_due_at = $7,
                   last_job_id = CASE WHEN timing.on_time AND NOT EXISTS (
                                           SELECT 1 FROM portaqor.job j WHERE j.id = s.last_job_id AND j.finished_at IS NULL)
                                      AND NOT EXISTS (
                                           SELECT 1 FROM portaqor.job j WHERE j.environment = $1 AND j.site = $2 AND j.job_type = $11 AND j.single_key = $19
                                              AND j.finished_at IS NULL)
                                      AND NOT ($24 AND EXISTS (
                                           SELECT 1 FROM portaqor.exclusive_lock l WHERE l.environment = $1 AND l.key_hash = $22
                                              AND (l.until IS NULL OR l.until >= clock_timestamp())))
                                      AND NOT EXISTS (
                                           SELECT 1 FROM portaqor.schedule_run r WHERE r.environment = $1 AND r.site = $2 AND r.name = $3 AND r.due_at = $6)
                                      THEN $9 ELSE s.last_job_id END
              FROM timing
             WHERE s.environment = $1 AND s.site = $2 AND s.name = $3 AND s.definition_hash = $4 AND s.next_due_at = $5
         RETURNING last_job_id IS NOT DISTINCT FROM $9 AS start, timing.on_time
        ), run AS (
            INSERT INTO portaqor.schedule_run (environment, site, name, due_at, outcome, job_id, skipped)
            SELECT $1, $2, $3, $6, CASE WHEN start THEN 'started' WHEN on_time THEN 'overlap' ELSE 'missed' END,
                   CASE WHEN start THEN $9::uuid END, CASE WHEN on_time THEN $10 ELSE $10 + 1 END
              FROM moved
            ON CONFLICT (environment, site, name, due_at) DO NOTHING
         RETURNING outcome, skipped
        ), queued AS (
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures,
                reference, context, input, record_table, record_id, single_key, single_checked, lock_name, lock_hash, lock_checked)
            SELECT $9, $1, $2, $11, $12, 'schedule', $3, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23 FROM run WHERE outcome = 'started'
        )
        SELECT outcome, skipped FROM run
        """;

    /// <summary>$1 job. A retry of a scheduled job takes the same lock as an automatic or manual run.</summary>
    public const string LockForRetry = """
        SELECT 1 FROM portaqor.schedule s JOIN portaqor.job j
          ON s.environment = j.environment AND s.site = j.site AND s.name = j.originator_name
         WHERE j.id = $1 AND j.originator_kind = 'schedule' FOR NO KEY UPDATE OF s
        """;

    /// <summary>
    /// $1 job. Only a direct run takes the schedule back. A child job can have the same originator.
    /// Treat older jobs as direct runs. Their history can expire before the job itself.
    /// </summary>
    public const string Retry = """
        WITH direct AS (
            SELECT j.environment, j.site, j.originator_name AS name FROM portaqor.job j
             WHERE j.id = $1 AND j.originator_kind = 'schedule'
               AND j.context->>'scheduleChild' IS DISTINCT FROM 'true'
        ), claimed AS (
            UPDATE portaqor.schedule s SET last_job_id = $1 FROM direct d
             WHERE s.environment = d.environment AND s.site = d.site AND s.name = d.name
               AND NOT EXISTS (SELECT 1 FROM portaqor.job j WHERE j.id = s.last_job_id AND j.finished_at IS NULL)
         RETURNING 1
        )
        SELECT portaqor.require(NOT EXISTS (SELECT 1 FROM direct) OR EXISTS (SELECT 1 FROM claimed), 'PQ004')
        """;

    // The definition hash covers the sites. A retry keeps the job ID but changes its revision.
    public const string Snapshot = "s.environment || '/' || encode(s.definition_hash, 'hex') || '/' || coalesce(s.last_job_id::text, '') || '/' || coalesce(j.revision::text, '')";

    /// <summary>
    /// $1 environment, $2 site, $3 name, $4 hash, $5 snapshot from the staff page or null.
    /// Check the last job after taking the schedule lock so a concurrent retry is visible even if it has already ended.
    /// </summary>
    public const string ManualGuard = $"""
        SELECT portaqor.require(EXISTS (
            SELECT 1 FROM portaqor.schedule s LEFT JOIN portaqor.job j ON j.id = s.last_job_id
             WHERE s.environment = $1 AND s.site = $2 AND s.name = $3 AND s.definition_hash = $4
               AND (j.id IS NULL OR j.finished_at IS NOT NULL)
               AND ($5::text IS NULL OR {Snapshot} = $5)), 'PQ004')
        """;

    /// <summary>$1 environment, $2 site, $3 name, $4 job, $5 type, $6 version, $7 max failures, $8 reference, $9 context, $10 input, $11 record table,
    /// $12 record, $13 key of OneAtATime, $14 whether the type has it, $15 name and $16 hash of the lock from Exclusive,
    /// $17 whether the type has one. Another unfinished job with that key is a conflict, which the unique index finds.</summary>
    public const string Manual = """
        WITH s AS (
            UPDATE portaqor.schedule s SET last_job_id = $4
             WHERE s.environment = $1 AND s.site = $2 AND s.name = $3
               AND NOT EXISTS (SELECT 1 FROM portaqor.job j WHERE j.id = s.last_job_id AND j.finished_at IS NULL)
         RETURNING 1
        ), run AS (
            INSERT INTO portaqor.schedule_run (environment, site, name, due_at, outcome, job_id)
            SELECT $1, $2, $3, clock_timestamp(), 'manual', $4 FROM s
        )
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures,
            reference, context, input, record_table, record_id, single_key, single_checked, lock_name, lock_hash, lock_checked)
        SELECT $4, $1, $2, $5, $6, 'schedule', $3, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17 FROM s
        RETURNING id
        """;
}
