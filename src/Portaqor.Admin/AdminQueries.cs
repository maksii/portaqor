using Npgsql;
using NpgsqlTypes;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Admin;

/// <summary>What a list shows: only rows that match every filter that is set, and with <see cref="Before"/> only older ones.</summary>
internal sealed record ListFilter
{
    public Guid? Before { get; init; }

    public string? Environment { get; init; }

    public string? Site { get; init; }

    /// <summary>State of a job, code of a problem, endpoint of a delivery or caller of an event.</summary>
    public string? Kind { get; init; }

    /// <summary>Type of a job, or name of an event or of a message.</summary>
    public string? Name { get; init; }

    /// <summary>State of the job of a delivery or of an event.</summary>
    public string? State { get; init; }

    /// <summary>What a request or an audit entry is about, one of these. Null for all.</summary>
    public string[]? Work { get; init; }

    /// <summary>Work that is left out.</summary>
    public string[]? NotWork { get; init; }

    /// <summary>Codes that are left out.</summary>
    public string[]? NotKinds { get; init; }

    /// <summary>Object ID of a staff member, or <c>command</c> for the command line.</summary>
    public string? Staff { get; init; }

    /// <summary>The row that it is about, in any table.</summary>
    public Guid? Record { get; init; }

    public DateTimeOffset? From { get; init; }

    /// <summary>The first moment after the period.</summary>
    public DateTimeOffset? To { get; init; }

    public Guid? Contact { get; init; }

    public string? Reference { get; init; }

    public Guid? Job { get; init; }

    /// <summary>Audit only: entries whose outcome is unknown.</summary>
    public bool Unknown { get; init; }
}

/// <param name="Rows">At most <see cref="AdminQueries.PageSize"/>.</param>
/// <param name="HasMore">Older rows exist.</param>
internal sealed record ListPage(IReadOnlyList<AdminRow> Rows, bool HasMore);

/// <summary>
/// Everything that the staff page reads. Inputs, results, progress, webhook bodies and state values are never selected, only their size, so no
/// page can show them by mistake.
/// </summary>
internal sealed class AdminQueries(IDatabase database)
{
    public const int PageSize = 50;

    // With a plan for the actual values PostgreSQL drops unused filters and can use the partial indexes.
    private const string PlanForValues = "SELECT set_config('plan_cache_mode', 'force_custom_plan', true)";

    public Task<ListPage> JobsAsync(ListFilter filter, CancellationToken cancellationToken, int size = PageSize) => ListAsync(
        JobsSql(filter),
        filter,
        [
            Text(filter.Environment), Text(filter.Site), Text(filter.Kind), Text(filter.Name), Id(filter.Contact), Text(filter.Reference), Id(filter.Job), Id(filter.Record),
            Moment(filter.From), Moment(filter.To),
        ],
        cancellationToken,
        size);

    /// <summary>Denied and failed requests.</summary>
    public Task<ListPage> ProblemsAsync(ListFilter filter, CancellationToken cancellationToken, int size = PageSize) => ListAsync(
        ProblemsSql(filter),
        filter,
        [
            Text(filter.Environment), Text(filter.Site), Text(filter.Kind), Texts(filter.Work), Id(filter.Contact), Text(filter.Reference), Texts(filter.NotKinds), Texts(filter.NotWork),
            Id(filter.Record), Moment(filter.From), Moment(filter.To),
        ],
        cancellationToken,
        size);

    public Task<ListPage> AuditAsync(ListFilter filter, CancellationToken cancellationToken, int size = PageSize) => ListAsync(
        AuditSql(filter),
        filter,
        [
            Text(filter.Environment), Text(filter.Site), Texts(filter.Work), Id(filter.Contact), Text(filter.Reference),
            new() { Value = filter.Unknown, NpgsqlDbType = NpgsqlDbType.Boolean }, Id(filter.Job), Texts(filter.NotWork), Text(filter.Staff), Id(filter.Record),
            Moment(filter.From), Moment(filter.To),
        ],
        cancellationToken,
        size);

    /// <summary>
    /// Messages to other systems. A job can be deleted before its delivery. Then the last answer still says whether the message arrived.
    /// </summary>
    public Task<ListPage> DeliveriesAsync(ListFilter filter, CancellationToken cancellationToken, int size = PageSize) => ListAsync(
        DeliveriesSql(filter),
        filter,
        [
            Text(filter.Environment), Text(filter.Site), Text(filter.Kind), Id(filter.Contact), Id(filter.Job), Text(filter.State), Text(filter.Name), Text(filter.Reference),
        ],
        cancellationToken,
        size);

    private const string DeliveryState =
        "coalesce(j.state, CASE WHEN d.last_try_at IS NULL THEN NULL WHEN d.last_error IS NULL THEN 'succeeded' ELSE 'failed' END)";

    /// <summary>Incoming events. <see cref="ListFilter.Before"/> is the ID of a job, because it is in the order of arrival.</summary>
    public Task<ListPage> IncomingAsync(ListFilter filter, CancellationToken cancellationToken, int size = PageSize) => ListAsync(
        """
        SELECT i.job_id, i.environment, i.site, i.caller, i.event, i.event_id, i.contact_id,
               -- A repetition under another ID is counted where the content is remembered, in the row without an event name.
               greatest(i.duplicates, (SELECT max(c.duplicates) FROM portaqor.incoming_event c
                                        WHERE c.job_id = i.job_id AND c.event = '' AND starts_with(c.event_id, 'body:'))) AS duplicates,
               i.received_at, i.reference, j.state
          FROM portaqor.incoming_event i LEFT JOIN portaqor.job j ON j.id = i.job_id
         WHERE i.event <> '' AND ($1::uuid IS NULL OR i.job_id < $1)
           AND ($3::text IS NULL OR i.environment = $3)
           AND ($4::text IS NULL OR i.caller = $4)
           AND ($5::text IS NULL OR i.event = $5)
           AND ($6::uuid IS NULL OR i.contact_id = $6)
           AND ($7::text IS NULL OR j.state = $7)
           AND ($8::text IS NULL OR i.reference = $8)
         ORDER BY i.job_id DESC
         LIMIT $2
        """,
        filter,
        [Text(filter.Environment), Text(filter.Kind), Text(filter.Name), Id(filter.Contact), Text(filter.State), Text(filter.Reference)],
        cancellationToken,
        size);

    /// <summary>One job, its timeline, steps, inputs and log entries.</summary>
    public Task<IReadOnlyList<IReadOnlyList<AdminRow>>> JobAsync(Guid id, CancellationToken cancellationToken) => ReadAsync(
        [
            new("""
                SELECT id, environment, site, job_type, job_version, state, originator_kind, contact_id, originator_name, is_public, released,
                       attempt, worker_id, lease_until, failures, max_failures, deferrals, percent, step, wait_name, revision,
                       CASE WHEN wait_deadline = 'infinity' THEN wait_continue_at ELSE wait_deadline END AS wait_deadline, wait_deadline = 'infinity' AS wait_continues,
                       (SELECT name FROM portaqor.instance WHERE id = j.worker_id) AS worker_name, now() AS observed_at,
                       resubmitted_from, resubmitted_as, (context->>'publicStart')::boolean AS public_start,
                       EXISTS (SELECT 1 FROM portaqor.job WHERE id = j.resubmitted_from) AS source_kept,
                       EXISTS (SELECT 1 FROM portaqor.job WHERE id = j.resubmitted_as) AS child_kept,
                       cancel_requested_at, cancel_requested_by, cancel_closed_at, error_code, reference, trace_id, record_table, record_id, file_id, created_at, discarded_at,
                       ends, EXISTS (SELECT 1 FROM portaqor.job WHERE id = j.ends) AS ended_kept,
                       (SELECT e.id FROM portaqor.job e WHERE e.ends = j.id ORDER BY e.created_at DESC LIMIT 1) AS end_work,
                       lock_name, (SELECT x.job_id FROM portaqor.exclusive_lock x WHERE x.environment = j.environment AND x.key_hash = j.lock_hash) AS lock_job,
                       EXISTS (SELECT 1 FROM portaqor.exclusive_lock x WHERE x.environment = j.environment AND x.key_hash = j.lock_hash
                                  AND (x.until IS NULL OR x.until >= now())) AS lock_taken,
                       run_after, started_at, finished_at, coalesce(lease_until < now(), false) AS lease_expired, octet_length(input::text) AS input_bytes, octet_length(result::text) AS result_bytes,
                       octet_length(progress::text) AS progress_bytes, jsonb_array_length(item_failures) AS failed_items,
                       jsonb_path_query_array(item_failures, '$[0 to 99]') AS first_failed_items
                  FROM portaqor.job j WHERE id = $1
                """) { Parameters = { Id(id) } },
            // Each table keeps its newest rows and says how many there are.
            new("""
                SELECT seq, at, kind, attempt, duration_ms, detail, (SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1) AS total
                  FROM portaqor.job_timeline WHERE job_id = $1 ORDER BY seq DESC LIMIT 1000
                """) { Parameters = { Id(id) } },
            new("""
                SELECT * FROM (
                    SELECT name, attempt, duration_ms, finished_at, octet_length(result::text) AS result_bytes, (SELECT count(*) FROM portaqor.job_step WHERE job_id = $1) AS total
                      FROM portaqor.job_step WHERE job_id = $1 ORDER BY finished_at DESC, name DESC LIMIT 1000) s
                 ORDER BY finished_at, name
                """) { Parameters = { Id(id) } },
            new("""
                SELECT * FROM (
                    SELECT seq, name, originator_kind, contact_id, originator_name, received_at, used_by,
                           CASE WHEN originator_kind <> 'deadline' THEN octet_length(value::text) END AS value_bytes,
                           (SELECT count(*) FROM portaqor.job_input WHERE job_id = $1 AND name <> '') AS total
                      FROM portaqor.job_input WHERE job_id = $1 AND name <> '' ORDER BY seq DESC LIMIT 1000) i
                 ORDER BY seq
                """) { Parameters = { Id(id) } },
            new("""
                SELECT id, at, attempt, level, category, event_id, message, exception, (SELECT count(*) FROM portaqor.log_entry WHERE job_id = $1) AS total
                  FROM portaqor.log_entry WHERE job_id = $1 ORDER BY id DESC LIMIT 1000
                """) { Parameters = { Id(id) } },
        ],
        cancellationToken);

    /// <summary>Everything with one reference: requests, jobs, audit and log entries.</summary>
    public Task<IReadOnlyList<IReadOnlyList<AdminRow>>> ReferenceAsync(string reference, CancellationToken cancellationToken) => ReadAsync(
        [
            new("""
                SELECT * FROM (
                    SELECT id, at, environment, site, operation, originator_kind, contact_id, originator_name, code, status, rule, reason, record_table,
                           record_id, duration_ms, timing, reference, trace_id, (SELECT count(*) FROM portaqor.request_problem WHERE reference = $1) AS total
                      FROM portaqor.request_problem WHERE reference = $1 ORDER BY id DESC LIMIT 100) p
                 ORDER BY id
                """) { Parameters = { Text(reference) } },
            new("""
                SELECT * FROM (
                    SELECT id, environment, site, job_type, state, originator_kind, contact_id, originator_name, released, error_code, reference, trace_id,
                           failures, max_failures, percent, step, created_at, started_at, run_after, wait_name,
                           CASE WHEN wait_deadline = 'infinity' THEN wait_continue_at ELSE wait_deadline END AS wait_deadline, coalesce(lease_until < now(), false) AS lease_expired, finished_at,
                           record_table, record_id, (SELECT count(*) FROM portaqor.job WHERE reference = $1) AS total
                      FROM portaqor.job WHERE reference = $1 ORDER BY id DESC LIMIT 100) j
                 ORDER BY id
                """) { Parameters = { Text(reference) } },
            new("""
                WITH found AS MATERIALIZED (
                    SELECT id FROM portaqor.audit_entry
                     WHERE reference = $1 OR (operation = 'staff job.resubmit' AND outcome = 'succeeded'
                           AND job_id = ANY(ARRAY(SELECT id FROM portaqor.job WHERE reference = $1 AND resubmitted_from IS NOT NULL)))
                )
                SELECT id, environment, site, originator_kind, contact_id, originator_name, operation, record_table, record_id, rule, roles, reference,
                       job_id, intended_at, outcome, outcome_at, outcome IS NULL AND due_at < now() AS unknown, detail, erased_at, is_start,
                       (SELECT count(*) FROM found) AS total
                  FROM portaqor.audit_entry WHERE id = ANY(ARRAY(SELECT id FROM found ORDER BY id DESC LIMIT 100))
                 ORDER BY id
                """) { Parameters = { Text(reference) } },
            new("""
                SELECT * FROM (
                    SELECT id, at, attempt, level, category, event_id, message, exception, (SELECT count(*) FROM portaqor.log_entry WHERE reference = $1) AS total
                      FROM portaqor.log_entry WHERE reference = $1 ORDER BY id DESC LIMIT 1000) l
                 ORDER BY id
                """) { Parameters = { Text(reference) } },
        ],
        cancellationToken);

    /// <summary>Shared by every dashboard filter. Include all live instances, even when more recent ones stopped.</summary>
    public Task<IReadOnlyList<IReadOnlyList<AdminRow>>> OverviewAsync(CancellationToken cancellationToken, bool paused = false) => ReadAsync(
        [
            new("""
                WITH instances AS (
                    SELECT id, name, version, host_version, roles, job_slots, health, activity, started_at, seen_at, stopped_at,
                           stopped_at IS NULL AND seen_at > now() - interval '1 minute' AS alive,
                           row_number() OVER (ORDER BY started_at DESC) AS recent
                      FROM portaqor.instance
                )
                SELECT i.id, i.name, i.version, i.host_version, i.roles, i.job_slots, i.health, i.started_at, i.seen_at, i.stopped_at,
                       i.alive, i.stopped_at IS NULL AND NOT i.alive AND i.seen_at > now() - interval '1 hour' AS lost, coalesce(j.running, 0) AS running,
                       -- The requests of the last half hour count, also of an instance that is gone.
                       CASE WHEN i.seen_at > now() - interval '31 minutes' THEN i.activity END AS activity
                  FROM instances i
                  LEFT JOIN (SELECT worker_id, count(*) AS running FROM portaqor.job WHERE state = 'running' GROUP BY worker_id) j ON j.worker_id = i.id
                 WHERE i.recent <= 100 OR i.seen_at > now() - interval '1 hour' ORDER BY i.started_at DESC
                """),
            new("""
                SELECT environment, site, job_type, count(*) AS queued,
                       count(*) FILTER (WHERE run_after <= now() AND (NOT $1 OR released)) AS ready,
                       now() - min(run_after) FILTER (WHERE run_after <= now() AND (NOT $1 OR released)) AS oldest_ready
                  FROM portaqor.job WHERE state = 'queued' GROUP BY 1, 2, 3 ORDER BY 1, 2, 3
                """) { Parameters = { new() { Value = paused, NpgsqlDbType = NpgsqlDbType.Boolean } } },
            new("""
                SELECT j.environment, j.site, j.job_type, j.job_version, count(*) AS jobs, min(j.created_at) AS oldest
                  FROM portaqor.job j
                 WHERE j.state = 'queued'
                   AND NOT EXISTS (SELECT 1 FROM portaqor.instance i
                                    WHERE i.stopped_at IS NULL AND i.seen_at > now() - interval '1 minute'
                                      AND (j.job_type || ':' || j.job_version) = ANY (i.job_types))
                 GROUP BY 1, 2, 3, 4 ORDER BY 1, 2, 3, 4
                """),
            new("""
                SELECT environment, site, state, count(*) AS jobs, count(*) FILTER (WHERE job_type LIKE 'webhook:%') AS webhooks,
                       -- Another worker takes over within seconds, so a minute is not normal.
                       count(*) FILTER (WHERE lease_until < now() - interval '1 minute') AS expired
                  FROM (SELECT environment, site, state, job_type, lease_until FROM portaqor.job WHERE state = 'running'
                        UNION ALL
                        SELECT environment, site, state, job_type, NULL FROM portaqor.job WHERE state = 'waiting') j GROUP BY 1, 2, 3
                """),
            new("""
                SELECT (SELECT count(file_id) FROM portaqor.temporary_file_slot) AS file_slots_used,
                       (SELECT count(*) FROM portaqor.temporary_file_slot) AS file_slots,
                       (SELECT coalesce(sum(reserved_bytes), 0)::bigint FROM portaqor.temporary_file) AS file_bytes,
                       pg_database_size(current_database()) AS database_bytes
                """),
            new("""
                SELECT environment, site, reason, sum(calls)::bigint AS calls, max(hour) AS last_hour
                  FROM portaqor.refusal_count
                 WHERE hour BETWEEN date_trunc('hour', now(), 'UTC') - interval '23 hours' AND date_trunc('hour', now(), 'UTC')
                 GROUP BY 1, 2, 3 ORDER BY 4 DESC, 1, 2, 3
                """),
            new("""
                SELECT environment, site, count(paused_at) AS paused, count(*) FILTER (WHERE paused_at IS NULL) AS failing
                  FROM portaqor.webhook_endpoint WHERE failures > 0 OR paused_at IS NOT NULL GROUP BY 1, 2
                """),
        ],
        cancellationToken);

    /// <summary>Deliveries that are not sent yet, the longest waiting first, and the endpoints that fail or are paused.</summary>
    public Task<IReadOnlyList<IReadOnlyList<AdminRow>>> WaitingDeliveriesAsync(CancellationToken cancellationToken) => ReadAsync(
        [
            new("""
                SELECT d.id, d.environment, d.site, d.endpoint, d.event_type, d.job_id, j.state, d.tries, d.last_status, d.last_error, d.created_at,
                       j.run_after AS next_try_at, j.released, count(*) OVER () AS total
                  FROM (SELECT id, state, run_after, released FROM portaqor.job WHERE state = 'queued' AND job_type LIKE 'webhook:%'
                        UNION ALL
                        SELECT id, state, run_after, released FROM portaqor.job WHERE state = 'running' AND job_type LIKE 'webhook:%') j
                  JOIN portaqor.webhook_delivery d ON d.job_id = j.id
                 ORDER BY d.created_at
                 LIMIT 20
                """),
            new("""
                SELECT environment, site, name, failures, failing_since, paused_at, changed_by FROM portaqor.webhook_endpoint
                 WHERE failures > 0 OR paused_at IS NOT NULL ORDER BY 1, 2, 3
                """),
        ],
        cancellationToken);

    /// <summary>Temporary files, the oldest first, and what the live distribution holds.</summary>
    public Task<IReadOnlyList<IReadOnlyList<AdminRow>>> TemporaryAsync(CancellationToken cancellationToken) => ReadAsync(
        [
            new("""
                SELECT f.id, f.environment, f.site, f.contact_id, f.content_type, f.reserved_bytes, f.size_bytes, f.scan, f.job_id,
                       f.created_at, f.completed_at, f.delete_after <= now() AS due, count(*) OVER () AS total
                  FROM portaqor.temporary_file f ORDER BY f.created_at LIMIT 256
                """),
            new("""
                SELECT environment, site, kind, count(*) AS events, min(created_at) AS oldest, max(created_at) AS newest
                  FROM portaqor.event GROUP BY 1, 2, 3 ORDER BY 1, 2, 3
                """),
            // How many people and entries, and never who or what.
            new("""
                SELECT environment, site, scope, scope_key, coalesce(viewers, 0) AS viewers, coalesce(entries, 0) AS entries, bytes, changed_at, next_expiry, last_expiry, count(*) OVER () AS total
                  FROM (SELECT environment, site, scope, scope_key, count(DISTINCT contact_id) AS viewers
                          FROM portaqor.live_presence WHERE expires_at > now() GROUP BY 1, 2, 3, 4) v
                  FULL JOIN (SELECT environment, site, name AS scope, scope_key, count(*) AS entries, sum(pg_column_size(value))::bigint AS bytes, max(changed_at) AS changed_at,
                                    min(expires_at) AS next_expiry, max(expires_at) AS last_expiry
                               FROM (SELECT * FROM portaqor.shared_state UNION ALL SELECT * FROM portaqor.ephemeral_state) entries
                              WHERE expires_at > now() AND (viewers IS NULL OR portaqor.state_present(environment, site, scope_key, viewers)) GROUP BY 1, 2, 3, 4) s USING (environment, site, scope, scope_key)
                 ORDER BY coalesce(viewers, 0) DESC, coalesce(entries, 0) DESC, 1, 2, 3, 4 LIMIT 200
                """),
        ],
        cancellationToken);

    public async Task<IReadOnlyList<AdminRow>> SchedulesAsync(CancellationToken cancellationToken) => (await ReadAsync(
        [
            new($"""
                SELECT s.environment, s.site, s.name, s.cron, s.time_zone, s.next_due_at, s.last_job_id, encode(s.definition_hash, 'hex') AS definition_hash,
                       j.state AS last_state, j.created_at AS last_created_at, {ScheduleSql.Snapshot} AS snapshot,
                       -- Newest first. A run that somebody started by hand is no due time of the schedule.
                       (SELECT jsonb_agg(to_jsonb(r) ORDER BY r.due_at DESC)
                          FROM (SELECT due_at, outcome, skipped FROM portaqor.schedule_run
                                 WHERE environment = s.environment AND site = s.site AND name = s.name AND outcome <> 'manual' ORDER BY due_at DESC LIMIT 10) r) AS runs
                  FROM portaqor.schedule s LEFT JOIN portaqor.job j ON j.id = s.last_job_id ORDER BY 1, 2, 3
                """),
        ],
        cancellationToken))[0];

    public async Task<IReadOnlyList<AdminRow>> LogSwitchesAsync(CancellationToken cancellationToken) => (await ReadAsync(
        [
            new("""
                SELECT id, environment, kind, contact_id, value, created_by, created_at, expires_at
                  FROM portaqor.log_switch WHERE expires_at > now() ORDER BY created_at
                """),
        ],
        cancellationToken))[0];

    /// <summary>What the audit entry of an action on a job needs. Null when the job does not exist.</summary>
    public async Task<AdminRow?> FindJobAsync(Guid id, CancellationToken cancellationToken) => (await ReadAsync(
        [new("SELECT environment, site, reference, released FROM portaqor.job WHERE id = $1") { Parameters = { Id(id) } }], cancellationToken))[0].SingleOrDefault();

    /// <summary>The same for a delivery.</summary>
    public async Task<AdminRow?> FindDeliveryAsync(Guid id, CancellationToken cancellationToken) => (await ReadAsync(
        [
            new("""
                SELECT d.environment, d.site, d.job_id, j.reference
                  FROM portaqor.webhook_delivery d LEFT JOIN portaqor.job j ON j.id = d.job_id WHERE d.id = $1
                """) { Parameters = { Id(id) } },
        ],
        cancellationToken))[0].SingleOrDefault();

    /// <summary>The same for a log switch that still counts.</summary>
    public async Task<AdminRow?> FindLogSwitchAsync(Guid id, CancellationToken cancellationToken) => (await ReadAsync(
        [new("SELECT environment, kind, contact_id, value FROM portaqor.log_switch WHERE id = $1 AND expires_at > now()") { Parameters = { Id(id) } }],
        cancellationToken))[0].SingleOrDefault();

    private async Task<ListPage> ListAsync(string sql, ListFilter filter, IEnumerable<NpgsqlParameter> filters, CancellationToken cancellationToken, int size = PageSize)
    {
        var list = new NpgsqlBatchCommand(sql) { Parameters = { Id(filter.Before), new() { Value = size + 1L, NpgsqlDbType = NpgsqlDbType.Bigint } } };
        foreach (var value in filters) list.Parameters.Add(value);
        var rows = (await ReadAsync([new(PlanForValues), list], cancellationToken))[1];
        return new ListPage([.. rows.Take(size)], rows.Count > size);
    }

    /// <summary>The statements that depend on the filter, for the check that none of them reads a whole table.</summary>
    internal static IReadOnlyList<string> Lists(ListFilter filter) => [JobsSql(filter), ProblemsSql(filter), AuditSql(filter), DeliveriesSql(filter)];

    private static string JobsSql(ListFilter filter) =>
        $"""
        SELECT id, environment, site, job_type, job_version, state, originator_kind, contact_id, originator_name, is_public, released,
               attempt, failures, max_failures, percent, step, wait_name, CASE WHEN wait_deadline = 'infinity' THEN wait_continue_at ELSE wait_deadline END AS wait_deadline,
               cancel_requested_at, error_code, reference,
               record_table, record_id, created_at, run_after, started_at, finished_at, coalesce(lease_until < now(), false) AS lease_expired
          FROM portaqor.job
         WHERE ($1::uuid IS NULL OR id < $1)
           AND ($3::text IS NULL OR environment = $3)
           AND ($4::text IS NULL OR site = $4)
           AND ($5::text IS NULL OR state = $5)
           AND ($6::text IS NULL OR job_type = $6)
           AND ($7::uuid IS NULL OR contact_id = $7)
           AND ($8::text IS NULL OR reference = $8)
           AND ($9::uuid IS NULL OR id = $9)
           AND ($10::uuid IS NULL OR record_id = $10)
           AND ($11::timestamptz IS NULL OR created_at >= $11)
           AND ($12::timestamptz IS NULL OR created_at < $12)
           {EnvironmentsOf("job", filter)}
         ORDER BY id DESC
         LIMIT $2
        """;

    private static string ProblemsSql(ListFilter filter) =>
        $"""
        SELECT id, at, environment, site, operation, originator_kind, contact_id, originator_name, code, status, rule, reason, record_table,
               record_id, duration_ms, timing, reference, trace_id
          FROM portaqor.request_problem
         WHERE ($1::uuid IS NULL OR id < $1)
           AND ($3::text IS NULL OR environment = $3)
           AND ($4::text IS NULL OR site = $4)
           AND ($5::text IS NULL OR code = $5)
           AND ($6::text[] IS NULL OR {OneOf("operation", "$6", filter.Work)})
           AND ($7::uuid IS NULL OR contact_id = $7)
           AND ($8::text IS NULL OR reference = $8)
           AND ($9::text[] IS NULL OR code <> ALL ($9))
           AND ($10::text[] IS NULL OR operation <> ALL ($10))
           AND ($11::uuid IS NULL OR record_id = $11)
           AND ($12::timestamptz IS NULL OR at >= $12)
           AND ($13::timestamptz IS NULL OR at < $13)
           {EnvironmentsOf("request_problem", filter)}
         ORDER BY id DESC
         LIMIT $2
        """;

    private static string AuditSql(ListFilter filter) =>
        $"""
        SELECT id, environment, site, originator_kind, contact_id, originator_name, operation, record_table, record_id, rule, roles, reference,
               job_id, intended_at, outcome, outcome_at, outcome IS NULL AND due_at < now() AS unknown, detail, erased_at, is_start
          FROM portaqor.audit_entry
         WHERE ($1::uuid IS NULL OR id < $1)
           AND ($3::text IS NULL OR environment = $3)
           AND ($4::text IS NULL OR site = $4)
           AND ($5::text[] IS NULL OR {OneOf("operation", "$5", filter.Work)})
           AND ($6::uuid IS NULL OR contact_id = $6)
           AND ($7::text IS NULL OR reference = $7 OR
                (operation = 'staff job.resubmit' AND outcome = 'succeeded'
                 AND job_id = ANY(ARRAY(SELECT id FROM portaqor.job WHERE reference = $7 AND resubmitted_from IS NOT NULL))))
           AND ($8::boolean IS NOT TRUE OR outcome IS NULL AND due_at < now())
           -- One successful staff action belongs to the original job and to its new job.
           AND ($9::uuid IS NULL OR job_id = $9 OR
                (operation = 'staff job.resubmit' AND outcome = 'succeeded'
                 AND job_id = (SELECT resubmitted_as FROM portaqor.job WHERE id = $9)))
           AND ($10::text[] IS NULL OR operation <> ALL ($10))
           AND ($11::text IS NULL OR originator_kind = 'staff' AND originator_name = $11)
           AND ($12::uuid IS NULL OR record_id = $12)
           AND ($13::timestamptz IS NULL OR intended_at >= $13)
           AND ($14::timestamptz IS NULL OR intended_at < $14)
           {EnvironmentsOf("audit_entry", filter)}
         ORDER BY id DESC
         LIMIT $2
        """;

    private static string DeliveriesSql(ListFilter filter) =>
        $"""
        SELECT d.id, d.environment, d.site, d.endpoint, d.event_type, d.contact_id, octet_length(d.body) AS body_bytes, d.job_id, j.state,
               {DeliveryState} AS delivery_state,
               d.tries, d.last_status, d.last_error, d.last_try_at, d.created_at, j.run_after AS next_try_at, j.reference
          FROM portaqor.webhook_delivery d LEFT JOIN portaqor.job j ON j.id = d.job_id
         WHERE ($1::uuid IS NULL OR d.id < $1)
           AND ($3::text IS NULL OR d.environment = $3)
           AND ($4::text IS NULL OR d.site = $4)
           AND ($5::text IS NULL OR d.endpoint = $5)
           AND ($6::uuid IS NULL OR d.contact_id = $6)
           AND ($7::uuid IS NULL OR d.job_id = $7)
           AND ($8::text IS NULL OR {DeliveryState} = $8)
           AND ($9::text IS NULL OR d.event_type = $9)
           AND ($10::text IS NULL OR j.reference = $10)
           {EnvironmentsOf("webhook_delivery", filter, "d.")}
         ORDER BY d.id DESC
         LIMIT $2
        """;

    /// <summary>
    /// The indexes begin with the environment. For a filter that names only a site, its few values are looked up one by one in the index, so a site
    /// with few rows needs no scan of the table, and rows of a former environment are found as well.
    /// </summary>
    private static string EnvironmentsOf(string table, ListFilter filter, string row = "") => filter is not { Site: not null, Environment: null } ? "" :
        $"""
        AND {row}environment = ANY (ARRAY(
                WITH RECURSIVE e AS (
                    SELECT min(environment) AS name FROM portaqor.{table}
                    UNION ALL
                    SELECT (SELECT min(environment) FROM portaqor.{table} WHERE environment > e.name) FROM e WHERE e.name IS NOT NULL
                )
                SELECT name FROM e WHERE name IS NOT NULL))
        """;

    /// <summary>One value as an equality, because only then the index of the column also gives the order.</summary>
    private static string OneOf(string column, string parameter, string[]? values) =>
        values is [_] ? $"{column} = ({parameter}::text[])[1]" : $"{column} = ANY ({parameter})";

    /// <summary>All statements in one round trip.</summary>
    /// <returns>The rows of each statement, in the same order.</returns>
    private async Task<IReadOnlyList<IReadOnlyList<AdminRow>>> ReadAsync(IReadOnlyList<NpgsqlBatchCommand> statements, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection) { Timeout = 15 };
        foreach (var statement in statements) batch.BatchCommands.Add(statement);
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            var results = new List<IReadOnlyList<AdminRow>>(statements.Count);
            do results.Add(await AdminRow.ReadAsync(reader, cancellationToken));
            while (await reader.NextResultAsync(cancellationToken));
            return results;
        }
        catch (NpgsqlException exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    private static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Texts(string[]? values) => new() { Value = (object?)values ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    private static NpgsqlParameter Moment(DateTimeOffset? value) => new() { Value = (object?)value?.UtcDateTime ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    private static NpgsqlParameter Id(Guid? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };
}
