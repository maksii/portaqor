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
               next_due_at = CASE WHEN s.definition_hash = excluded.definition_hash THEN s.next_due_at
                                  ELSE ($8::timestamptz[])[array_position($3::text[], excluded.name)] END
         WHERE s.definition_hash = excluded.definition_hash OR s.definition_seen_at < now() - interval '2 minutes'
        RETURNING name, next_due_at
        """;

    /// <summary>$1 environment, $2 site, $3 name. Simultaneous runs wait here. Only the statement after it then sees whether the job of the other one still runs.</summary>
    public const string Lock = """
        SELECT 1 FROM portaqor.schedule WHERE environment = $1 AND site = $2 AND name = $3 FOR NO KEY UPDATE
        """;

    /// <summary>
    /// $1 environment, $2 site, $3 name, $4 hash, $5 due time that was read, $6 newest due time, $7 next, $8 start, $9 job, $10 skipped due times, $11 type,
    /// $12 version, $13 max failures, $14 reference, $15 context, $16 input, $17 record table, $18 record. Each due time runs once: the update succeeds only
    /// while the old due time still stands, and the primary key of <c>schedule_run</c> holds even when the clock hour repeats.
    /// </summary>
    public const string Run = """
        WITH moved AS (
            UPDATE portaqor.schedule s
               SET next_due_at = $7,
                   last_job_id = CASE WHEN $8 AND NOT EXISTS (
                                           SELECT 1 FROM portaqor.job j WHERE j.id = s.last_job_id AND j.finished_at IS NULL)
                                      THEN $9 ELSE s.last_job_id END
             WHERE s.environment = $1 AND s.site = $2 AND s.name = $3 AND s.definition_hash = $4 AND s.next_due_at = $5
         RETURNING last_job_id IS NOT DISTINCT FROM $9 AS start
        ), run AS (
            INSERT INTO portaqor.schedule_run (environment, site, name, due_at, outcome, job_id, skipped)
            SELECT $1, $2, $3, $6, CASE WHEN start THEN 'started' WHEN $8 THEN 'overlap' ELSE 'missed' END,
                   CASE WHEN start THEN $9::uuid END, $10
              FROM moved
            ON CONFLICT (environment, site, name, due_at) DO NOTHING
         RETURNING outcome
        )
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures,
            reference, context, input, record_table, record_id)
        SELECT $9, $1, $2, $11, $12, 'schedule', $3, $13, $14, $15, $16, $17, $18 FROM run WHERE outcome = 'started'
        RETURNING id
        """;

    /// <summary>$1 environment, $2 site, $3 name. The schedule must exist and its last job must have ended.</summary>
    public const string ManualGuard = """
        SELECT portaqor.require(EXISTS (
            SELECT 1 FROM portaqor.schedule s
             WHERE s.environment = $1 AND s.site = $2 AND s.name = $3
               AND NOT EXISTS (SELECT 1 FROM portaqor.job j WHERE j.id = s.last_job_id AND j.finished_at IS NULL)), 'PQ004')
        """;

    /// <summary>$1 environment, $2 site, $3 name, $4 job, $5 type, $6 version, $7 max failures, $8 reference, $9 context, $10 input, $11 record table, $12 record.</summary>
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
            reference, context, input, record_table, record_id)
        SELECT $4, $1, $2, $5, $6, 'schedule', $3, $7, $8, $9, $10, $11, $12 FROM s
        RETURNING id
        """;
}
