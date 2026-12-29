namespace Portaqor.Traverse;

/// <summary>The statements of the engine about many jobs: claims, renewals and sweeps.</summary>
internal static class EngineSql
{
    /// <summary>
    /// Before a claim. A claim need not wait for the disk: when a crash loses it, the job is queued again, and <c>worker_id</c> in the fence keeps the
    /// first owner out. Otherwise the lock would be held for a whole disk write.
    /// </summary>
    public const string Unsynchronized = "SELECT set_config('synchronous_commit', 'off', true)";

    /// <summary>
    /// One instance claims at a time. Only claims raise the number of running jobs, so the counts that the claim reads cannot be too low, and the
    /// limits are exact.
    /// </summary>
    public const string Lock = "SELECT pg_advisory_xact_lock(1347375700, 2)";

    // A long queue can wait for the same few locks. Let PostgreSQL hash the held keys once instead of looking them up for every
    // job. The sets must fit in memory even in a small database. When many jobs hold locks (also while waiting for input), use
    // the primary key instead. Both paths let a job resume with its own lock. Jobs without locks need neither.
    private const string LockLimit = "256";

    private const string Held = $"""
        held AS MATERIALIZED (
            SELECT environment, key_hash, job_id FROM portaqor.exclusive_lock
             WHERE until IS NULL OR until >= statement_timestamp() LIMIT {LockLimit}
        )
        """;

    private const string LockAvailable = $"""
        (j.lock_hash IS NULL OR CASE WHEN (SELECT count(*) FROM held) = {LockLimit} THEN NOT EXISTS (
            SELECT 1 FROM portaqor.exclusive_lock x
             WHERE x.environment = j.environment AND x.key_hash = j.lock_hash AND x.job_id IS DISTINCT FROM j.id
               AND (x.until IS NULL OR x.until >= statement_timestamp()))
         ELSE (j.environment, j.lock_hash) NOT IN (SELECT environment, key_hash FROM held)
           OR (j.environment, j.lock_hash, j.id) IN (SELECT environment, key_hash, job_id FROM held WHERE job_id IS NOT NULL)
         END)
        """;

    /// <summary>
    /// $1 free slots, $2 instance, $3 environments, $4 sites, $5 most running for each site, $6 types, $7 lowest and $8 highest version, $9 most running
    /// for each site and type, $10 most running for a contact, $11 most running public jobs of a site, $12 lease, $13 most running for systems,
    /// $14 most running for one source, $15 most running for systems on one site, $16 end-work attempt limits by type for the first claim.
    /// </summary>
    /// <remarks>
    /// <c>lane</c> jumps through the index of the queue, one step for each site, public or not, type and version. So neither thousands of waiting jobs of one
    /// site nor jobs of an unknown type cost anything. <c>site_rank</c> is the number of running jobs of the site plus the place in its queue: the
    /// lowest goes first, and between equal sites the one that was served longest ago. A result smaller than $1 does not mean that the queue is
    /// empty.
    /// <para>
    /// Events, catch-ups and webhooks are work of systems; their types, and only theirs, have a colon. All of it together has $13, and one source
    /// (a calling system, an endpoint or a catch-up) has $14, over all its types and sites, and all of it on one site $15, so that workers stay free
    /// for people. Inside a site the
    /// two kinds take turns: <c>class_rank</c> is the number of running jobs of the kind plus the place in its queue. Who goes first between equal
    /// ranks is the kind that did not start last. <c>job_turn</c> keeps that in a second row, whose name with a colon no site can have: it has the
    /// time of the last claim that took only work of systems.
    /// </para>
    /// <para>
    /// Of the candidates for one free lock of <c>Exclusive</c>, only the oldest takes part in the turn between sites. PostgreSQL may update the
    /// chosen rows in any order. The trigger <c>job_lock</c> still decides if an operation takes the lock during the claim.
    /// </para>
    /// </remarks>
    public const string Claim = $"""
        WITH RECURSIVE
        {Held},
        known_site AS (
            SELECT * FROM unnest($3::text[], $4::text[], $5::int[]) AS s (environment, site, site_max)
        ),
        known_type AS (
            SELECT *, CASE WHEN strpos(job_type, ':') > 0 THEN regexp_replace(job_type, '^(hook:[^:]*):.*', '\1') END AS source
              FROM unnest($6::text[], $7::int[], $8::int[], $9::int[]) AS t (job_type, min_version, max_version, type_max)
        ),
        running AS MATERIALIZED (
            SELECT environment, site, job_type, contact_id, is_public FROM portaqor.job WHERE state = 'running'
        ),
        site_load AS MATERIALIZED (
            SELECT environment, site, count(*) AS n, count(*) FILTER (WHERE is_public) AS n_public,
                   count(*) FILTER (WHERE strpos(job_type, ':') > 0) AS n_system
              FROM running GROUP BY 1, 2
        ),
        source_load AS MATERIALIZED (
            SELECT regexp_replace(job_type, '^(hook:[^:]*):.*', '\1') AS source, count(*) AS n FROM running WHERE strpos(job_type, ':') > 0 GROUP BY 1
        ),
        system_load AS MATERIALIZED (
            SELECT coalesce(sum(n), 0) AS n FROM source_load
        ),
        type_load AS MATERIALIZED (
            SELECT environment, site, job_type, count(*) AS n FROM running GROUP BY 1, 2, 3
        ),
        contact_load AS MATERIALIZED (
            SELECT environment, site, contact_id, count(*) AS n FROM running WHERE contact_id IS NOT NULL GROUP BY 1, 2, 3
        ),
        lane AS (
            (SELECT environment, site, is_public, job_type, job_version
               FROM portaqor.job WHERE state = 'queued'
              ORDER BY environment, site, is_public, job_type, job_version LIMIT 1)
            UNION ALL
            SELECT n.* FROM lane l CROSS JOIN LATERAL (
                SELECT j.environment, j.site, j.is_public, j.job_type, j.job_version
                  FROM portaqor.job j
                 WHERE j.state = 'queued'
                   AND (j.environment, j.site, j.is_public, j.job_type, j.job_version)
                     > (l.environment, l.site, l.is_public, l.job_type, l.job_version)
                 ORDER BY j.environment, j.site, j.is_public, j.job_type, j.job_version LIMIT 1) n
        ),
        open_lane AS MATERIALIZED (
            SELECT l.*, s.site_max, t.type_max, t.source, coalesce(src.n, 0) AS source_n,
                   coalesce(sl.n, 0) AS site_n, coalesce(sl.n_public, 0) AS public_n, coalesce(tl.n, 0) AS type_n,
                   CASE WHEN t.source IS NULL THEN coalesce(sl.n - sl.n_system, 0) ELSE coalesce(sl.n_system, 0) END AS class_n,
                   ARRAY(SELECT c.contact_id FROM contact_load c
                          WHERE c.environment = l.environment AND c.site = l.site AND c.n >= $10) AS full_contacts
              FROM lane l
              JOIN known_site s ON s.environment = l.environment AND s.site = l.site
              JOIN known_type t ON t.job_type = l.job_type AND l.job_version BETWEEN t.min_version AND t.max_version
              LEFT JOIN site_load sl ON sl.environment = l.environment AND sl.site = l.site
              LEFT JOIN type_load tl ON tl.environment = l.environment AND tl.site = l.site AND tl.job_type = l.job_type
              LEFT JOIN source_load src ON src.source = t.source
             WHERE coalesce(sl.n, 0) < s.site_max
               AND coalesce(tl.n, 0) < t.type_max
               AND (NOT l.is_public OR coalesce(sl.n_public, 0) < $11)
               AND (t.source IS NULL OR (coalesce(src.n, 0) < $14 AND (SELECT n FROM system_load) < $13 AND coalesce(sl.n_system, 0) < $15))
        ),
        take AS (
            SELECT least($1, ceil($1::numeric / greatest(1, count(DISTINCT (environment, site)))) + 1)::int AS n FROM open_lane
        ),
        candidate AS (
            SELECT DISTINCT ON (o.environment, c.lock_hash, CASE WHEN c.lock_hash IS NULL THEN c.id END)
                   o.environment, o.site, o.is_public, o.job_type, o.site_max, o.type_max, o.site_n, o.public_n, o.type_n,
                   o.source, o.source_n, o.class_n, c.*
              FROM open_lane o CROSS JOIN LATERAL (
                SELECT j.id, j.run_after, j.contact_id, j.lock_hash
                  FROM portaqor.job j
                 WHERE j.state = 'queued'
                   AND j.environment = o.environment AND j.site = o.site AND j.is_public = o.is_public
                   AND j.job_type = o.job_type AND j.job_version = o.job_version
                   AND j.run_after <= statement_timestamp()
                   AND (j.contact_id IS NULL OR j.contact_id <> ALL (o.full_contacts))
                   AND {LockAvailable}
                 ORDER BY j.run_after, j.id
                 LIMIT (SELECT n FROM take)) c
             ORDER BY o.environment, c.lock_hash, CASE WHEN c.lock_hash IS NULL THEN c.id END, c.run_after, c.id
        ),
        ranked AS (
            SELECT c.*,
                   c.type_n + row_number() OVER (PARTITION BY c.environment, c.site, c.job_type ORDER BY c.run_after, c.id) AS type_rank,
                   c.public_n + row_number() OVER (PARTITION BY c.environment, c.site, c.is_public ORDER BY c.run_after, c.id) AS public_rank,
                   coalesce(cl.n, 0) + row_number() OVER (PARTITION BY c.environment, c.site, c.contact_id ORDER BY c.run_after, c.id) AS contact_rank
              FROM candidate c
              LEFT JOIN contact_load cl ON cl.environment = c.environment AND cl.site = c.site AND cl.contact_id = c.contact_id
        ),
        allowed AS (
            SELECT r.id, r.environment, r.site, r.run_after, r.site_max, r.site_n, r.source, r.source_n,
                   r.class_n + row_number() OVER (PARTITION BY r.environment, r.site, r.source IS NULL ORDER BY r.run_after, r.id) AS class_rank
              FROM ranked r
             WHERE r.type_rank <= r.type_max
               AND (NOT r.is_public OR r.public_rank <= $11)
               AND (r.contact_id IS NULL OR r.contact_rank <= $10)
        ),
        placed AS (
            SELECT a.*, t.last_started_at,
                   a.site_n + row_number() OVER (
                       PARTITION BY a.environment, a.site
                       ORDER BY a.class_rank, (a.source IS NOT NULL) = coalesce(y.last_started_at >= t.last_started_at, t.last_started_at IS NULL),
                                a.run_after, a.id) AS site_rank
              FROM allowed a
              LEFT JOIN portaqor.job_turn t ON t.environment = a.environment AND t.site = a.site
              LEFT JOIN portaqor.job_turn y ON y.environment = a.environment AND y.site = a.site || ':systems'
             WHERE a.source IS NULL OR a.class_rank <= $15
        ),
        sourced AS (
            SELECT p.*,
                   p.source_n + row_number() OVER (PARTITION BY p.source ORDER BY p.site_rank, p.last_started_at NULLS FIRST, p.run_after, p.id) AS source_rank
              FROM placed p
             WHERE p.site_rank <= p.site_max
        ),
        shared AS (
            SELECT s.*,
                   (SELECT n FROM system_load)
                       + row_number() OVER (PARTITION BY s.source IS NULL ORDER BY s.site_rank, s.last_started_at NULLS FIRST, s.run_after, s.id) AS system_rank
              FROM sourced s
             WHERE s.source IS NULL OR s.source_rank <= $14
        ),
        chosen AS (
            SELECT id FROM shared
             WHERE source IS NULL OR system_rank <= $13
             ORDER BY site_rank, last_started_at NULLS FIRST, run_after, id
             LIMIT $1
        ),
        locked AS (
            SELECT j.id FROM portaqor.job j
             WHERE j.id = ANY (ARRAY(SELECT id FROM chosen)) AND j.state = 'queued'
               FOR NO KEY UPDATE SKIP LOCKED
        ),
        claimed AS (
            UPDATE portaqor.job j
               SET state = 'running', attempt = j.attempt + 1, worker_id = $2,
                   max_failures = CASE WHEN j.ends IS NOT NULL AND j.attempt = 0 THEN coalesce(($16::jsonb ->> j.job_type)::int, j.max_failures)
                                       ELSE j.max_failures END,
                   lease_until = clock_timestamp() + $12,
                   started_at = coalesce(j.started_at, clock_timestamp()), revision = j.revision + 1
              FROM locked l
             WHERE j.id = l.id
         RETURNING j.*
        ),
        turn AS (
            INSERT INTO portaqor.job_turn (environment, site, last_started_at)
            SELECT DISTINCT environment, site, statement_timestamp() FROM claimed
            UNION ALL
            SELECT environment, site || ':systems', statement_timestamp() FROM claimed
             GROUP BY environment, site HAVING bool_and(strpos(job_type, ':') > 0)
            ON CONFLICT (environment, site) DO UPDATE SET last_started_at = excluded.last_started_at
        ),
        line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'started', attempt, jsonb_build_object('worker', $2::uuid) FROM claimed
        ),
        told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
            SELECT environment, site, environment || '/' || site || '/job/' || id, 'job', id::text, revision, contact_id,
                   {JobSql.Payload}
              FROM claimed
        )
        SELECT {ClaimedJob.Columns} FROM claimed
        """;

    /// <summary>
    /// While the deployment is paused: only what staff released, oldest first, without limits. $1 free slots, $2 instance, $3 types, $4 lowest and $5 highest
    /// version, $6 lease, $7 end-work attempt limits by type for the first claim.
    /// </summary>
    public const string ClaimPaused = $"""
        WITH {Held}, ready AS (
            SELECT j.id, j.environment, j.lock_hash, j.run_after FROM portaqor.job j
              JOIN unnest($3::text[], $4::int[], $5::int[]) AS t (job_type, min_version, max_version)
                ON t.job_type = j.job_type AND j.job_version BETWEEN t.min_version AND t.max_version
             WHERE j.state = 'queued' AND j.released AND j.run_after <= statement_timestamp()
               AND {LockAvailable}
             ORDER BY j.run_after, j.id LIMIT $1
               FOR NO KEY UPDATE OF j SKIP LOCKED
        ), locked AS (
            SELECT DISTINCT ON (environment, lock_hash, CASE WHEN lock_hash IS NULL THEN id END) id FROM ready
             ORDER BY environment, lock_hash, CASE WHEN lock_hash IS NULL THEN id END, run_after, id
        ), claimed AS (
            UPDATE portaqor.job j
               SET state = 'running', attempt = j.attempt + 1, worker_id = $2,
                   max_failures = CASE WHEN j.ends IS NOT NULL AND j.attempt = 0 THEN coalesce(($7::jsonb ->> j.job_type)::int, j.max_failures)
                                       ELSE j.max_failures END,
                   lease_until = clock_timestamp() + $6,
                   started_at = coalesce(j.started_at, clock_timestamp()), revision = j.revision + 1
              FROM locked l
             WHERE j.id = l.id
         RETURNING j.*
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'started', attempt, jsonb_build_object('worker', $2::uuid) FROM claimed
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
            SELECT environment, site, environment || '/' || site || '/job/' || id, 'job', id::text, revision, contact_id,
                   {JobSql.Payload}
              FROM claimed
        )
        SELECT {ClaimedJob.Columns} FROM claimed
        """;

    /// <summary>After a claim whose answer was lost: running jobs of this instance that it does not know. $1 instance, $2 jobs it knows, $3 lease.</summary>
    public const string ClaimLost = $"""
        UPDATE portaqor.job
           SET lease_until = clock_timestamp() + $3
         WHERE state = 'running' AND worker_id = $1 AND id <> ALL ($2::uuid[])
        RETURNING {ClaimedJob.Columns}
        """;

    /// <summary>$1 jobs, $2 attempts, $3 instance, $4 lease. A job that is missing from the answer is lost.</summary>
    public const string Renew = """
        WITH held AS (
            SELECT j.id
              FROM portaqor.job j
              JOIN unnest($1::uuid[], $2::int[]) AS m (id, attempt) ON m.id = j.id AND m.attempt = j.attempt
             WHERE j.state = 'running' AND j.worker_id = $3
             ORDER BY j.id
               FOR NO KEY UPDATE OF j
        )
        UPDATE portaqor.job j
           SET lease_until = clock_timestamp() + $4
          FROM held h
         WHERE j.id = h.id
        RETURNING j.id, j.attempt, j.cancel_requested_at IS NOT NULL AS cancel_requested
        """;

    /// <summary>
    /// Jobs whose worker is gone. $1 paused. Returns those that have ended. A job that goes on waits no longer: its lease was the pause, and another one
    /// would let the job continue later than 90 seconds. It keeps its place at the front of the queue.
    /// </summary>
    public const string SweepLeases = $"""
        WITH lost AS (
            SELECT id FROM portaqor.job
             WHERE state = 'running' AND lease_until < clock_timestamp() AND (NOT $1::boolean OR released)
             ORDER BY id LIMIT 200
               FOR NO KEY UPDATE SKIP LOCKED
        ), j AS (
            UPDATE portaqor.job t
               SET failures = failures + 1,
                   state = CASE WHEN cancel_requested_at IS NOT NULL THEN 'cancelled'
                                WHEN failures + 1 >= max_failures THEN 'failed' ELSE 'queued' END,
                   finished_at = CASE WHEN cancel_requested_at IS NOT NULL OR failures + 1 >= max_failures THEN clock_timestamp() END,
                   lease_until = NULL, error_code = 'worker_lost', revision = revision + 1
              FROM lost
             WHERE t.id = lost.id
         RETURNING t.id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt, worker_id
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'worker_lost', attempt, jsonb_build_object('worker', worker_id, 'next', state) FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id IN (SELECT id FROM j WHERE state <> 'queued')
        ), told AS (
            {JobSql.Event}
        ), audited AS (
            {EndedJob.Audit} WHERE state <> 'queued'
        )
        SELECT {EndedJob.Columns} FROM j WHERE state <> 'queued'
        """;

    /// <summary>
    /// Jobs that go on without the input that did not come in time. $1 paused. Returns them. The stored answer "nobody" makes every later attempt take
    /// the same way. A job keeps its place at the front of the queue, as with an input.
    /// </summary>
    public const string ContinueWaits = $"""
        WITH late AS (
            SELECT id, wait_name AS waited, wait_continue AS wait FROM portaqor.job
             WHERE state = 'waiting' AND wait_deadline = 'infinity' AND wait_continue_at < statement_timestamp() AND (NOT $1::boolean OR released)
             ORDER BY wait_continue_at LIMIT 200
               FOR NO KEY UPDATE SKIP LOCKED
        ), j AS (
            UPDATE portaqor.job t
               SET state = 'queued', wait_name = NULL, wait_deadline = NULL, wait_continue = NULL, wait_continue_at = NULL, revision = revision + 1
              FROM late
             WHERE t.id = late.id
         RETURNING t.id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt, waited, wait
        ), nobody AS (
            INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, used_by) SELECT id, waited, 'null', 'deadline', wait FROM j
                ON CONFLICT DO NOTHING
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail) SELECT id, 'no_input', attempt, jsonb_build_object('input', waited) FROM j
        ), told AS (
            {JobSql.Event}
        )
        SELECT id FROM j
        """;

    /// <summary>Jobs that fail because their input did not come in time. $1 paused. Returns them.</summary>
    public const string SweepWaits = $"""
        WITH late AS (
            SELECT id FROM portaqor.job
             WHERE state = 'waiting' AND wait_deadline < statement_timestamp() AND (NOT $1::boolean OR released)
             ORDER BY wait_deadline LIMIT 200
               FOR NO KEY UPDATE SKIP LOCKED
        ), j AS (
            UPDATE portaqor.job t
               SET state = 'failed', finished_at = clock_timestamp(), error_code = 'input_deadline',
                   wait_name = NULL, wait_deadline = NULL, revision = revision + 1
              FROM late
             WHERE t.id = late.id
         RETURNING t.id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'failed', attempt, jsonb_build_object('reason', 'input_deadline') FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id IN (SELECT id FROM j)
        ), told AS (
            {JobSql.Event}
        ), audited AS (
            {EndedJob.Audit}
        )
        SELECT {EndedJob.Columns} FROM j
        """;

    /// <summary>
    /// Jobs of a type or version that no living instance can run. Compare the supported versions once per group,
    /// even if a large backlog has built up before a worker can take over.
    /// </summary>
    public const string NobodyKnows = """
        SELECT j.environment, j.site, j.job_type, j.job_version, j.jobs, j.oldest
          FROM (SELECT environment, site, job_type, job_version, count(*) AS jobs, min(created_at) AS oldest
                  FROM portaqor.job WHERE state = 'queued' GROUP BY 1, 2, 3, 4) j
         WHERE NOT EXISTS (SELECT 1 FROM portaqor.instance i
                            WHERE i.stopped_at IS NULL AND i.seen_at > now() - interval '1 minute'
                              AND (j.job_type || ':' || j.job_version) = ANY (i.job_types))
         ORDER BY 1, 2, 3, 4
        """;
}
