namespace Portaqor.Traverse;

/// <summary>
/// The statements that change one job. Each protects a rule that code around it cannot protect, so read the remarks before changing one.
/// </summary>
/// <remarks>
/// A worker's unit of work starts with the fence that <see cref="Storage.UnitOfWork"/> adds. Every change that a page can see raises
/// <c>revision</c> and writes an event in the same statement.
/// </remarks>
internal static class JobSql
{
    /// <summary>
    /// What an event says about a job, for a query that returns the changed one. Every event has the newest progress data, so a page never shows data
    /// beside a state to which it does not belong. Too much data is only mentioned: the table of events is copied to every instance. PostgreSQL writes a space
    /// after each colon and comma, which makes the 1 KB of <see cref="Echo.Frame"/> half as long again at most.
    /// </summary>
    public const string Payload = """
        jsonb_build_object('state', state, 'percent', percent, 'step', step, 'cancelClosed', cancel_closed_at IS NOT NULL OR cancel_requested_at IS NOT NULL)
        || CASE WHEN progress IS NULL OR progress = 'null'::jsonb THEN '{}'::jsonb
                WHEN context->>'liveProgressBytes' = '0' OR octet_length(progress::text) > coalesce((context->>'liveProgressBytes')::int * 3 / 2, 1536)
                     THEN '{"dataOmitted":true}'::jsonb
                WHEN context ? 'liveProgressBytes'
                     THEN jsonb_build_object('jobType', job_type, 'progressBytes', context->'liveProgressBytes', 'limitedData', progress)
                ELSE jsonb_build_object('jobType', job_type, 'data', progress) END
        """;

    /// <summary>Tells the pages that follow the job. For a query named <c>j</c> that returns the changed job.</summary>
    public const string Event = $"""
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
        SELECT environment, site, environment || '/' || site || '/job/' || id, 'job', id::text, revision, contact_id,
               {Payload}
          FROM j
        """;

    /// <summary>$1 job, $2 percent, $3 step, $4 data.</summary>
    public const string Progress = $"""
        WITH j AS (
            UPDATE portaqor.job SET percent = $2, step = $3, progress = $4, revision = revision + 1 WHERE id = $1
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision
        )
        {Event}
        """;

    /// <summary>$1 job, $2 name, $3 attempt, $4 result, $5 duration in ms. A second step with the same name fails, so a finished one is never replaced.</summary>
    public const string StepSave = """
        INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) VALUES ($1, $2, $3, $4, $5)
        """;

    /// <summary>
    /// $1 job, $2 final state, $3 result, $4 error code, $5 detail for the timeline, $6 duration in ms, $7 failed items. From the same
    /// transaction on nobody can read the temporary file of the job.
    /// </summary>
    public const string Finish = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET state = $2, result = $3, error_code = $4, item_failures = $7, finished_at = clock_timestamp(), lease_until = NULL,
                   percent = CASE WHEN $2 IN ('succeeded', 'partly_succeeded') THEN 100 ELSE percent END, revision = revision + 1
             WHERE id = $1
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, duration_ms, detail)
            SELECT id, state, attempt, $6, $5::jsonb FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = $1
        )
        {Event}
        """;

    /// <summary>
    /// $1 job, $2 error code, $3 detail, $4 delay before the next attempt, $5 duration in ms. The database decides whether there is a next one. A job whose
    /// cancellation was requested has none: it ends as cancelled, unless this was its last attempt anyway. Returns it then.
    /// </summary>
    public const string Failed = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET failures = failures + 1,
                   state = CASE WHEN failures + 1 >= max_failures THEN 'failed'
                                WHEN cancel_requested_at IS NOT NULL THEN 'cancelled' ELSE 'queued' END,
                   finished_at = CASE WHEN failures + 1 >= max_failures OR cancel_requested_at IS NOT NULL THEN clock_timestamp() END,
                   run_after = clock_timestamp() + $4,
                   lease_until = NULL, error_code = $2, revision = revision + 1
             WHERE id = $1
         RETURNING id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, duration_ms, detail)
            SELECT id, CASE state WHEN 'queued' THEN 'attempt_failed' ELSE state END, attempt, $5, $3::jsonb FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = (SELECT id FROM j WHERE state <> 'queued')
        ), told AS (
            {Event}
        ), audited AS (
            {EndedJob.Audit} WHERE state = 'cancelled'
        )
        SELECT {EndedJob.Columns} FROM j WHERE state = 'cancelled'
        """;

    /// <summary>
    /// $1 job, $2 delay, $3 reason for the timeline, $4 duration in ms. It does not count as a failure. With delay 0 <c>run_after</c> stays, so
    /// interrupted work goes before new work of the site. A job whose cancellation was requested meanwhile ends here.
    /// </summary>
    public const string GiveBack = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET state = CASE WHEN cancel_requested_at IS NULL THEN 'queued' ELSE 'cancelled' END,
                   finished_at = CASE WHEN cancel_requested_at IS NULL THEN NULL ELSE clock_timestamp() END,
                   run_after = CASE WHEN $2 > interval '0' THEN clock_timestamp() + $2 ELSE run_after END,
                   deferrals = deferrals + CASE WHEN $2 > interval '0' THEN 1 ELSE 0 END,
                   lease_until = NULL, revision = revision + 1
             WHERE id = $1
         RETURNING id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt, deferrals
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = (SELECT id FROM j WHERE state = 'cancelled')
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, duration_ms, detail)
            SELECT id, CASE state WHEN 'cancelled' THEN 'cancelled' ELSE 'given_back' END, attempt, $4, jsonb_build_object('reason', $3::text)
              FROM j
             WHERE deferrals <= 3 OR deferrals % 20 = 0 OR state = 'cancelled'
        ), told AS (
            {Event}
        ), audited AS (
            {EndedJob.Audit} WHERE state = 'cancelled'
        )
        SELECT {EndedJob.Columns} FROM j WHERE state = 'cancelled'
        """;

    /// <summary>
    /// $1 job, $2 input name, $3 wait, such as <c>approval#2</c> for the second wait on <c>approval</c>. Takes the oldest unused input, unless this
    /// wait has one from an earlier run.
    /// </summary>
    public const string WaitTake = """
        UPDATE portaqor.job_input
           SET used_by = $3
         WHERE job_id = $1
           AND seq = (SELECT min(seq) FROM portaqor.job_input WHERE job_id = $1 AND name = $2 AND used_by IS NULL)
           AND NOT EXISTS (SELECT 1 FROM portaqor.job_input WHERE job_id = $1 AND used_by = $3)
        """;

    /// <summary>
    /// $1 job, $2 its file. From now on every statement treats the job as one without a file. Changes nothing when it is released already.
    /// </summary>
    public const string ReleaseFile = """
        WITH j AS (
            UPDATE portaqor.job SET file_id = NULL WHERE id = $1 AND file_id = $2 RETURNING id, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt) SELECT id, 'file_released', attempt FROM j
        )
        UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE id = $2 AND job_id = (SELECT id FROM j)
        """;

    /// <summary>$1 job, $2 wait.</summary>
    public const string WaitRead = """
        SELECT value, originator_kind, contact_id, originator_name, received_at FROM portaqor.job_input WHERE job_id = $1 AND used_by = $2
        """;

    /// <summary>
    /// $1 job, $2 input name, $3 wait, $4 time allowed, $5 duration in ms, $6 whether the job goes on without an answer at the deadline. Then
    /// <c>wait_continue_at</c> has the time, because an instance of an older version fails every job whose <c>wait_deadline</c> has passed. Releases the job only when there is still no input. The page that sends one locks
    /// the same row first, so no wake-up is lost. Without its file the job could not go on, so it waits no longer than the file is kept. A job whose
    /// cancellation was requested does not wait: it ends here. $7 frees the exclusive key only for an actual input wait. Returns the job when it was released.
    /// </summary>
    public const string Wait = WaitStart + WaitEnd;

    /// <summary>As <see cref="Wait"/>, with $8 percent, $9 step, $10 data. Only release of the attempt flushes progress.</summary>
    public const string WaitWithProgress = WaitStart + "percent = $8, step = $9, progress = $10,\n" + WaitEnd;

    private const string WaitStart = "WITH j AS (\n    UPDATE portaqor.job SET\n";

    private const string WaitEnd = $"""
                   state = CASE WHEN cancel_requested_at IS NULL THEN 'waiting' ELSE 'cancelled' END,
                   finished_at = CASE WHEN cancel_requested_at IS NULL THEN NULL ELSE clock_timestamp() END,
                   wait_name = CASE WHEN cancel_requested_at IS NULL THEN $2 END,
                   wait_deadline = CASE WHEN cancel_requested_at IS NOT NULL THEN NULL WHEN $6 THEN 'infinity'
                       ELSE LEAST(clock_timestamp() + $4, (SELECT f.delete_after FROM portaqor.temporary_file f WHERE f.id = file_id)) END,
                   wait_continue_at = CASE WHEN cancel_requested_at IS NULL AND $6
                       THEN LEAST(clock_timestamp() + $4, (SELECT f.delete_after FROM portaqor.temporary_file f WHERE f.id = file_id)) END,
                   wait_continue = CASE WHEN cancel_requested_at IS NULL AND $6 THEN $3 END,
                   lease_until = NULL, revision = revision + 1
             WHERE id = $1 AND NOT EXISTS (SELECT 1 FROM portaqor.job_input WHERE job_id = $1 AND used_by = $3)
         RETURNING id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt, wait_name
        ), unlocked AS (
            DELETE FROM portaqor.exclusive_lock WHERE $7::boolean AND job_id = (SELECT id FROM j WHERE state = 'waiting')
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, duration_ms, detail)
            SELECT id, state, attempt, $5, CASE WHEN wait_name IS NOT NULL THEN jsonb_build_object('input', wait_name) END FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = (SELECT id FROM j WHERE state = 'cancelled')
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
            SELECT environment, site, environment || '/' || site || '/job/' || id, 'job', id::text, revision, contact_id,
                   {Payload}
                   || CASE WHEN wait_name IS NULL THEN jsonb_build_object() ELSE jsonb_build_object('input', wait_name) END
              FROM j
        )
        SELECT {EndedJob.Columns} FROM j
        """;

    /// <summary>
    /// $1 job, $2 wait, such as <c>#2</c> for the second delay, $3 time, $4 duration in ms. Releases the job unless this delay was stored before: a worker
    /// can only have claimed it again after <c>run_after</c>. The queue does the rest, so nothing has to end the delay. As <see cref="Wait"/> for files
    /// and a requested cancellation.
    /// </summary>
    public const string Delay = WaitStart + DelayEnd;

    /// <summary>As <see cref="Delay"/>, with $5 percent, $6 step, $7 data.</summary>
    public const string DelayWithProgress = WaitStart + "percent = $5, step = $6, progress = $7,\n" + DelayEnd;

    // A poll (~) has its own durable start and result. Keep a single summary of its pauses, including the last worker for ReadWaitAsync.
    // The first start stays. When the same poll gives the job back again, fold that attempt's start into the summary too.
    private const string DelayEnd = $"""
                   state = CASE WHEN cancel_requested_at IS NULL THEN 'queued' ELSE 'cancelled' END,
                   finished_at = CASE WHEN cancel_requested_at IS NULL THEN NULL ELSE clock_timestamp() END,
                   run_after = LEAST(clock_timestamp() + $3, (SELECT f.delete_after FROM portaqor.temporary_file f WHERE f.id = file_id)),
                   lease_until = NULL, revision = revision + 1
             WHERE id = $1 AND NOT EXISTS (SELECT 1 FROM portaqor.job_input WHERE job_id = $1 AND used_by = $2)
         RETURNING id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt, run_after, worker_id
        ), passed AS (
            INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, used_by)
            SELECT id, '', 'null', 'deadline', $2 FROM j WHERE NOT starts_with($2, '~')
        ), previous AS (
            DELETE FROM portaqor.job_timeline
             WHERE starts_with($2, '~') AND job_id = $1 AND kind = 'delayed' AND detail->>'poll' = substr($2, 2)
               AND EXISTS (SELECT 1 FROM j WHERE state = 'queued')
         RETURNING (detail->>'pauses')::int AS pauses
        ), resumed AS (
            DELETE FROM portaqor.job_timeline
             WHERE job_id = $1 AND attempt = (SELECT attempt FROM j) AND kind = 'started' AND EXISTS (SELECT 1 FROM previous)
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, duration_ms, detail)
            SELECT id, CASE state WHEN 'queued' THEN 'delayed' ELSE state END, attempt, $4,
                   CASE WHEN state = 'queued' AND starts_with($2, '~') THEN
                            jsonb_build_object('until', run_after, 'poll', substr($2, 2), 'worker', worker_id,
                                               'pauses', 1 + coalesce((SELECT pauses FROM previous), 0))
                        WHEN state = 'queued' THEN jsonb_build_object('until', run_after) END FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = (SELECT id FROM j WHERE state = 'cancelled')
        ), told AS (
            {Event}
        )
        SELECT {EndedJob.Columns} FROM j
        """;

    /// <summary>$1 job. It must not have ended. The guard takes the lock too, so the statement after it sees the newest state.</summary>
    public const string UnfinishedGuard =
        "SELECT portaqor.require((SELECT true FROM portaqor.job WHERE id = $1 AND finished_at IS NULL FOR NO KEY UPDATE), 'PQ004')";

    /// <summary>
    /// $1 job. After taking the row lock, check the deadline even if the worker has not swept expired waits yet. A job that goes on after the deadline
    /// keeps a late input for its next wait.
    /// </summary>
    public const string InputLimit = """
        SELECT portaqor.require(wait_deadline IS NULL OR wait_deadline >= clock_timestamp(), 'PQ004'),
               portaqor.require((SELECT count(*) < 100 FROM portaqor.job_input WHERE job_id = $1 AND used_by IS NULL), 'PQ002')
          FROM portaqor.job WHERE id = $1
        """;

    /// <summary>
    /// $1 job, $2 input name, $3 value, $4 originator kind, $5 contact, $6 originator name, $7 ID of the input. With the ID a batch that is sent again
    /// stores nothing twice.
    /// </summary>
    public const string InputInsert = """
        INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, contact_id, originator_name, id) VALUES ($1, $2, $3, $4, $5, $6, $7)
        ON CONFLICT (id) DO NOTHING
        """;

    /// <summary>$1 job, $2 input name. Changes nothing when the job does not wait for it yet, or goes on without it because the deadline has passed.</summary>
    public const string InputWake = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET state = 'queued', wait_name = NULL, wait_deadline = NULL, wait_continue = NULL, wait_continue_at = NULL, revision = revision + 1
             WHERE id = $1 AND state = 'waiting' AND wait_name = $2 AND (wait_deadline <> 'infinity' OR wait_continue_at >= clock_timestamp())
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt) SELECT id, 'input', attempt FROM j
        )
        {Event}
        """;

    /// <summary>
    /// $1 job, $2 who, never the ID of a contact, $3 whether a job that ends at once gets an audit entry: a cancel by a page or by code. A queued or
    /// waiting job ends at once, a running one gets a mark. Changes nothing when it has ended.
    /// </summary>
    public const string Cancel = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET cancel_requested_at = coalesce(cancel_requested_at, clock_timestamp()),
                   cancel_requested_by = coalesce(cancel_requested_by, $2),
                   state = CASE WHEN state = 'running' THEN state ELSE 'cancelled' END,
                   finished_at = CASE WHEN state = 'running' THEN NULL ELSE clock_timestamp() END,
                   wait_name = NULL, wait_deadline = NULL, revision = revision + 1
             WHERE id = $1 AND finished_at IS NULL
         RETURNING id, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference,
                   state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, CASE state WHEN 'cancelled' THEN 'cancelled' ELSE 'cancel_requested' END, attempt,
                   jsonb_build_object('by', $2::text) FROM j
        ), file AS (
            UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE job_id = (SELECT id FROM j WHERE state = 'cancelled')
        ), told AS (
            {Event}
        ), audited AS (
            {EndedJob.Audit} WHERE state = 'cancelled' AND $3
        )
        SELECT {EndedJob.Columns} FROM j WHERE state = 'cancelled'
        """;

    /// <summary>$1 job. A job that has ended passes, because a page then gets what it wanted.</summary>
    public const string CancelGuard = """
        SELECT portaqor.require(
            (SELECT cancel_closed_at IS NULL OR finished_at IS NOT NULL FROM portaqor.job WHERE id = $1 FOR NO KEY UPDATE) IS NOT FALSE, 'PQ006')
        """;

    /// <summary>$1 job. Before <see cref="Cancel"/> for an erasure, which cannot wait for ever.</summary>
    public const string ReopenCancel = "UPDATE portaqor.job SET cancel_closed_at = NULL WHERE id = $1 AND finished_at IS NULL AND cancel_closed_at IS NOT NULL";

    /// <summary>
    /// $1 job. Returns whether nobody can cancel it any more. False: somebody was faster. The last look is at the row that the fence has locked. The event
    /// tells it to every page, whoever may cancel.
    /// </summary>
    public const string CloseCancel = $"""
        WITH j AS (
            UPDATE portaqor.job SET cancel_closed_at = clock_timestamp(), revision = revision + 1
             WHERE id = $1 AND cancel_closed_at IS NULL AND cancel_requested_at IS NULL
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt) SELECT id, 'cancel_closed', attempt FROM j
        ), told AS (
            {Event}
        )
        SELECT EXISTS (SELECT 1 FROM j) OR (SELECT cancel_closed_at IS NOT NULL FROM portaqor.job WHERE id = $1)
        """;

    /// <summary>$1 job.</summary>
    public const string RetryGuard =
        "SELECT portaqor.require((SELECT true FROM portaqor.job WHERE id = $1 AND state = 'failed' AND resubmitted_as IS NULL AND discarded_at IS NULL FOR NO KEY UPDATE), 'PQ004')";

    /// <summary>$1 job, $2 who. Finished steps stay, so the job goes on after the last one.</summary>
    public const string Retry = $"""
        WITH j AS (
            UPDATE portaqor.job
               SET state = 'queued', failures = 0, deferrals = 0, run_after = clock_timestamp() - interval '5 seconds', finished_at = NULL,
                   result = NULL, item_failures = NULL, error_code = NULL, cancel_requested_at = NULL, cancel_requested_by = NULL,
                   revision = revision + 1
             WHERE id = $1 AND state = 'failed'
         RETURNING id, environment, site, job_type, contact_id, state, percent, step, progress, context, cancel_requested_at, cancel_closed_at, revision, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'retried', attempt, jsonb_build_object('by', $2::text) FROM j
        ), told AS (
            {Event}
        )
        SELECT id FROM j
        """;

    /// <summary>$1 job, $2 who. For one job. The command <c>work release</c> does the same for a group.</summary>
    public const string Release = """
        WITH j AS (
            UPDATE portaqor.job SET released = true WHERE id = $1 AND NOT released AND finished_at IS NULL RETURNING id, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'released', attempt, jsonb_build_object('by', $2::text) FROM j
        )
        SELECT portaqor.require(EXISTS (SELECT 1 FROM j), 'PQ004')
        """;
}
