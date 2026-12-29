using System.Data;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Storage;

/// <summary>
/// Everything that this database holds about one contact in one environment. Values that a consumer wrote about this person into the job of
/// somebody else are not found.
/// </summary>
internal sealed class ContactData(IDatabase database, WorkUnits units, IJobControl jobs, IAuditTrail audit, IEnumerable<IRetentionTask> tasks, Registrations registrations, TimeProvider time)
{
    /// <summary>A running job ends at its time limit at the latest, and the content of a file goes with the next sweep.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    private static readonly TimeSpan ForEnds = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    // Running instances still store log entries that they have collected.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    // Custom scope keys can embed the contact ID with or without dashes. Keep other separators in the key significant.
    private const string EventMatch = """
        contact_id = $2 OR message_sender = 'contact:' || $2::uuid::text OR strpos(topic, $2::uuid::text) > 0
        OR (kind IN ('audience', 'live-audience', 'notice', 'private-state', 'state', 'presence') AND ((state_audience->'contacts') ? $2::uuid::text OR (payload->'contacts') ? $2::uuid::text OR strpos(lower(topic), $2::uuid::text) > 0
            OR strpos(lower(split_part(topic, '/', 5)), replace($2::uuid::text, '-', '')) > 0))
        """;

    private const string ContactKey = """
        strpos(lower(scope_key), $2::uuid::text) > 0 OR strpos(lower(scope_key), replace($2::uuid::text, '-', '')) > 0
        """;

    private const string StateMatch = $"""
        contact_id = $2 OR owner = 'contact:' || $2::uuid::text OR (audience->'contacts') ? $2::uuid::text OR {ContactKey}
        OR viewers && ARRAY(SELECT viewer_id FROM portaqor.live_presence WHERE environment = $1 AND contact_id = $2)
        OR strpos(lower(entry_key), $2::uuid::text) > 0 OR strpos(lower(entry_key), replace($2::uuid::text, '-', '')) > 0
        """;

    private const string NotificationMatch = $"contact_id = $2 OR exclude_contact_id = $2 OR $2 = ANY(contacts) OR {ContactKey}";

    // A named recipient may never have had permission to follow the scope. Notice wake-ups carry routing data only.
    internal const string EventExport = $"""
        SELECT site, CASE WHEN kind IN ('message', 'live-message') AND split_part(topic, '/', 3) = 'contact' AND contact_id IS DISTINCT FROM $2 THEN NULL
                          WHEN kind NOT IN ('audience', 'live-audience', 'notice', 'private-state') OR contact_id = $2 THEN topic END AS topic, kind,
               CASE WHEN kind NOT IN ('audience', 'live-audience', 'notice', 'private-state') OR contact_id = $2 THEN subject END AS subject,
               CASE WHEN kind NOT IN ('audience', 'live-audience', 'notice', 'private-state') THEN payload WHEN kind IN ('audience', 'live-audience') AND contact_id = $2 THEN payload->'data' END AS payload, created_at
          FROM portaqor.event WHERE environment = $1 AND ({EventMatch}) ORDER BY tx, seq
        """;

    /// <summary>Name in the export, and its rows. $1 environment, $2 contact.</summary>
    private static readonly (string Name, string Sql)[] Exports =
    [
        ("jobs", """
            SELECT id, site, job_type, state, originator_kind, contact_id, record_table, record_id, created_at, started_at, finished_at, step, progress,
                   context, input, result, item_failures, error_code, reference
              FROM portaqor.job WHERE id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) ORDER BY id
            """),
        ("exclusiveLocks", """
            SELECT site, name, job_id, since, until FROM portaqor.exclusive_lock WHERE environment = $1 AND contact_id = $2 ORDER BY since
            """),
        ("jobSteps", """
            SELECT job_id, name, result, finished_at FROM portaqor.job_step
             WHERE job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) ORDER BY job_id, finished_at
            """),
        ("jobInputs", """
            SELECT i.job_id, i.name, i.value, i.originator_kind, i.contact_id, i.received_at
              FROM portaqor.job_input i JOIN portaqor.job j ON j.id = i.job_id
             WHERE j.environment = $1 AND i.originator_kind <> 'deadline' AND (i.contact_id = $2 OR i.job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))))
             ORDER BY i.job_id, i.seq
            """),
        ("jobTimeline", """
            SELECT job_id, at, kind, attempt, duration_ms, detail FROM portaqor.job_timeline
             WHERE job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) ORDER BY job_id, seq
            """),
        ("createdRows", """
            SELECT job_id, row_table, row_id, claimed_at FROM portaqor.created_row
             WHERE job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) OR (environment = $1 AND row_table = 'contact' AND row_id = $2) ORDER BY claimed_at, row_id
            """),
        ("requests", """
            SELECT site, operation, state, status, CASE WHEN result_until <= statement_timestamp() THEN NULL ELSE result END AS result,
                   record_deleted, job_id, reference, created_at
              FROM portaqor.request_key WHERE environment = $1 AND contact_id = $2 ORDER BY created_at
            """),
        ("events", EventExport),
        ("notifications", $"""
            SELECT site, CASE WHEN contact_id = $2 THEN message_type END AS message_type,
                   CASE WHEN contact_id = $2 THEN scope END AS scope, CASE WHEN contact_id = $2 THEN scope_key END AS scope_key,
                   CASE WHEN contact_id = $2 THEN payload END AS payload, created_at
              FROM portaqor.notification
             WHERE environment = $1 AND ({NotificationMatch})
             ORDER BY site, created_at, id
            """),
        ("notificationReceipts", """
            SELECT site, lease_until, acknowledged_at FROM portaqor.notification_receipt
             WHERE environment = $1 AND contact_id = $2 ORDER BY site, notification_id
            """),
        ("presence", """
            SELECT site, scope, scope_key, min(since) AS since, max(expires_at) AS expires_at FROM portaqor.live_presence
             WHERE environment = $1 AND contact_id = $2 GROUP BY site, scope, scope_key ORDER BY 1, 2, 3
            """),
        ("presenceDetails", """
            SELECT site, scope, scope_key, details, set_at, expires_at FROM portaqor.live_presence_detail
             WHERE environment = $1 AND contact_id = $2 ORDER BY 1, 2, 3, 5
            """),
        ("sharedState", $"""
            SELECT site, CASE WHEN visible THEN name END AS name, CASE WHEN visible THEN ltrim(scope_key, '!') END AS scope_key,
                   CASE WHEN visible THEN entry_key END AS entry_key, CASE WHEN visible THEN value END AS value, changed_at, expires_at
              FROM (SELECT * FROM portaqor.shared_state UNION ALL SELECT * FROM portaqor.ephemeral_state) entries
             CROSS JOIN LATERAL (SELECT contact_id = $2 OR owner = 'contact:' || $2::uuid::text AS visible) access
             WHERE environment = $1 AND ({StateMatch}) ORDER BY 1, 2, 3, 4
            """),
        ("incomingEvents", """
            SELECT site, caller, event, event_id, job_id, reference, received_at
              FROM portaqor.incoming_event WHERE environment = $1 AND contact_id = $2 ORDER BY received_at
            """),
        ("webhookDeliveries", """
            SELECT id, site, endpoint, event_type, body, tries, last_status, created_at
              FROM portaqor.webhook_delivery WHERE environment = $1 AND contact_id = $2 ORDER BY id
            """),
        ("temporaryFiles", """
            SELECT id, site, name, content_type, size_bytes, created_at, delete_after
              FROM portaqor.temporary_file WHERE environment = $1 AND contact_id = $2 ORDER BY id
            """),
        ("audit", """
            SELECT id, site, originator_kind, originator_name, operation, record_table, record_id, rule, roles, reference, job_id, intended_at,
                   outcome, outcome_at, detail
              FROM portaqor.audit_entry
             WHERE environment = $1 AND (contact_id = $2 OR record_table IN ('contact', 'record') AND record_id = $2) ORDER BY id
            """),
        ("requestProblems", """
            SELECT id, at, site, operation, code, status, rule, reason, record_table, record_id, duration_ms, reference
              FROM portaqor.request_problem
             WHERE environment = $1 AND (contact_id = $2 OR record_table = 'contact' AND record_id = $2) ORDER BY id
            """),
        ("logEntries", """
            SELECT at, site, reference, job_id, level, category, message, exception, properties
              FROM portaqor.log_entry
             WHERE environment = $1 AND (contact_id = $2 OR job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2)))) ORDER BY id
            """),
        ("logSwitches", """
            SELECT kind, created_by, created_at, expires_at
              FROM portaqor.log_switch WHERE contact_id = $2 AND (environment = $1 OR environment IS NULL) ORDER BY created_at
            """),
    ];

    /// <summary>One unit of work. $1 environment, $2 contact.</summary>
    private static readonly string[] Erasure =
    [
        """
        SELECT portaqor.require(
            NOT EXISTS (SELECT 1 FROM portaqor.job
                         WHERE id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) AND finished_at IS NULL)
            AND NOT EXISTS (SELECT 1 FROM portaqor.temporary_file WHERE environment = $1 AND contact_id = $2), 'PQ004')
        """,
        """
        DELETE FROM portaqor.log_entry
         WHERE environment = $1 AND (contact_id = $2 OR job_id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))))
        """,
        $"""
        DELETE FROM portaqor.event
         WHERE environment = $1 AND ({EventMatch} OR subject IN (SELECT portaqor.contact_jobs($1, $2)::text))
        """,
        // Emptying the last recipient list would make a notification public to every signed-in contact.
        // Narrow shared audiences first. Delete any remaining match, including exclusions, with its receipts.
        """
        UPDATE portaqor.notification SET contacts = array_remove(contacts, $2)
         WHERE environment = $1 AND $2 = ANY(contacts) AND (cardinality(roles) > 0 OR cardinality(array_remove(contacts, $2)) > 0)
        """,
        $"DELETE FROM portaqor.notification WHERE environment = $1 AND ({NotificationMatch})",
        "DELETE FROM portaqor.notification_receipt WHERE environment = $1 AND contact_id = $2",
        "DELETE FROM portaqor.job WHERE id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2)))",
        """
        UPDATE portaqor.job_input i SET originator_kind = 'erased', contact_id = NULL, value = '{}'
          FROM portaqor.job j WHERE j.id = i.job_id AND j.environment = $1 AND i.contact_id = $2
        """,
        // Those of the contact's own jobs went with the jobs.
        "DELETE FROM portaqor.created_row WHERE environment = $1 AND row_table = 'contact' AND row_id = $2",
        "DELETE FROM portaqor.request_key WHERE environment = $1 AND contact_id = $2",
        .. EraseState("portaqor.shared_state"),
        .. EraseState("portaqor.ephemeral_state"),
        "DELETE FROM portaqor.webhook_delivery WHERE environment = $1 AND contact_id = $2",
        // Those of jobs went with the jobs. One of an operation stays until its end, because it keeps other work away.
        "UPDATE portaqor.exclusive_lock SET contact_id = NULL, originator_kind = 'erased' WHERE environment = $1 AND contact_id = $2",
        // The Dataverse event ID contains the row ID. The key hash alone is enough to recognize a repeated delivery.
        "UPDATE portaqor.incoming_event SET contact_id = NULL, event_id = 'erased' WHERE environment = $1 AND contact_id = $2",
        """
        DELETE FROM portaqor.request_problem
         WHERE environment = $1 AND (contact_id = $2 OR record_table = 'contact' AND record_id = $2)
        """,
        "DELETE FROM portaqor.log_switch WHERE contact_id = $2 AND (environment = $1 OR environment IS NULL)",
        """
        UPDATE portaqor.audit_entry SET contact_id = NULL, record_id = NULL, detail = NULL, erased_at = now()
         WHERE environment = $1 AND (contact_id = $2 OR record_table = 'contact' AND record_id = $2)
        """,
        // An export of a list can cover every environment, and the ID in its filter can be that of any record.
        """
        UPDATE portaqor.audit_entry SET record_id = NULL, detail = NULL, erased_at = now()
         WHERE $1::text IS NOT NULL AND record_id = $2 AND operation IN ('staff audit.export', 'staff problem.export')
        """,
    ];

    // A visit ending invalidates the whole entry. Otherwise keep other recipients without widening the audience.
    private static string[] EraseState(string table) =>
    [
        $"""
        UPDATE {table} SET audience = jsonb_set(audience, ARRAY['contacts'], (audience->'contacts') - $2::uuid::text)
         WHERE environment = $1 AND viewers IS NULL AND (audience->'contacts') ? $2::uuid::text
           AND (jsonb_array_length(audience->'contacts') > 1 OR jsonb_array_length(audience->'roles') > 0)
        """,
        $"""
        DELETE FROM {table} WHERE environment = $1 AND ({StateMatch})
        """,
    ];

    // An open page only extends the row that it has, so it does not come back before the page sets something again.
    private const string EraseDetails = $"DELETE FROM portaqor.live_presence_detail WHERE environment = $1 AND (contact_id = $2 OR {ContactKey})";

    /// <summary>Under the lock of <see cref="PresenceWriter"/>. $3 has the scopes that tell who comes and goes. A key that names the contact gets no event.</summary>
    private const string ErasePresence = $"""
        WITH gone AS (
            DELETE FROM portaqor.live_presence WHERE environment = $1 AND (contact_id = $2 OR {ContactKey})
         RETURNING environment, site, scope, scope_key, expires_at
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject)
        SELECT DISTINCT environment, site, environment || '/' || site || '/scope/' || scope || '/' || scope_key, 'presence', scope FROM gone
         WHERE scope = ANY ($3) AND expires_at > now() AND NOT ({ContactKey})
        """;

    /// <summary>Writes one JSON object with a list for each kind of data. File contents are not in it, only their names.</summary>
    public async Task ExportAsync(string environment, Guid contactId, TextWriter output, CancellationToken cancellationToken)
    {
        await using var connection = await SchemaVersion.OpenCheckedAsync(database, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using (var settings = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = '10min'", connection))
            await settings.ExecuteNonQueryAsync(cancellationToken);
        await output.WriteAsync("{", cancellationToken);
        for (var i = 0; i < Exports.Length; i++)
        {
            var (name, sql) = Exports[i];
            await output.WriteAsync(string.Create(CultureInfo.InvariantCulture, $"{(i == 0 ? "" : ",")}\n\"{name}\": ["), cancellationToken);
            await using var command = new NpgsqlCommand($"SELECT row_to_json(r)::text FROM ({sql}) r", connection) { CommandTimeout = 600 };
            command.Parameters.AddRange(Key(environment, contactId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            for (var row = 0; await reader.ReadAsync(cancellationToken); row++)
            {
                await output.WriteAsync(row == 0 ? "\n" : ",\n", cancellationToken);
                await output.WriteAsync(reader.GetString(0), cancellationToken);
            }

            await output.WriteAsync("]", cancellationToken);
        }

        await output.WriteLineAsync("\n}", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels unfinished jobs, deletes files and then erases everything at once. Audit entries stay without the person.
    /// </summary>
    /// <param name="entry">Who does it. It must not name the contact.</param>
    /// <param name="contactId">The contact.</param>
    /// <param name="report">Gets a line when it has to wait.</param>
    /// <param name="cancellationToken">Ends it. Cancelled jobs stay cancelled, everything else is then unchanged.</param>
    public async Task EraseAsync(AuditEntry entry, Guid contactId, Action<string> report, CancellationToken cancellationToken)
    {
        await using (await SchemaVersion.OpenCheckedAsync(database, cancellationToken)) { }
        var start = time.GetTimestamp();
        var cancelled = new HashSet<Guid>();
        var isSettled = false;
        while (true)
        {
            if (time.GetElapsedTime(start) > Longest)
                throw new PortaqorException(ErrorCode.Failed, "Nothing is erased: jobs of this contact still run, or files are in use. Run the command again later.");
            var waitsFor = await CancelJobsAsync(entry.Environment, contactId, cancelled, time.GetElapsedTime(start) < ForEnds, cancellationToken) ? "jobs that still run"
                : await DeleteFilesAsync(entry.Environment, contactId, cancellationToken) ? "files that are still in use"
                : null;
            if (waitsFor is null && isSettled && await TryEraseAsync(entry, contactId, cancellationToken)) return;
            report($"Waiting for {waitsFor ?? "log entries that are still being stored"}.");
            await Task.Delay(waitsFor is null ? Settle : Pause, time, cancellationToken);
            isSettled = waitsFor is null;
        }
    }

    private static NpgsqlParameter[] Key(string environment, Guid contactId) =>
        [new NpgsqlParameter<string> { TypedValue = environment }, new NpgsqlParameter<Guid> { TypedValue = contactId }];

    /// <returns>True while a job is not finished.</returns>
    private async Task<bool> CancelJobsAsync(string environment, Guid contactId, HashSet<Guid> cancelled, bool mayWait, CancellationToken cancellationToken)
    {
        // What works on the end of a job undoes what it had prepared, and needs its data for that. A job that cannot be cancelled any more does something that
        // must not stop halfway. Both get five minutes.
        var unfinished = await ReadIdsAsync(
            "SELECT id FROM portaqor.job WHERE id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) AND finished_at IS NULL", environment, contactId, cancellationToken);
        var ends = mayWait ? await ReadIdsAsync(
            "SELECT id FROM portaqor.job WHERE id = ANY (ARRAY(SELECT portaqor.contact_jobs($1, $2))) AND finished_at IS NULL AND (ends IS NOT NULL OR cancel_closed_at IS NOT NULL)", environment, contactId, cancellationToken) : [];
        foreach (var id in unfinished.Except(ends).Where(cancelled.Add))
        {
            var work = units.Begin();
            jobs.Cancel(work, id, "erase", evenIfTooLate: !mayWait);
            // Asking twice changes nothing.
            work.VerifyWith((_, _) => Task.FromResult(false));
            try
            {
                await work.CommitAsync(cancellationToken);
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Conflict)
            {
                // It has ended meanwhile, or can no longer be cancelled. Then it gets its time, and is asked again after it.
                if (exception.Reason == Traverse.JobControl.TooLate) cancelled.Remove(id);
            }
        }

        return unfinished.Count > 0;
    }

    /// <returns>True while a file is there.</returns>
    private async Task<bool> DeleteFilesAsync(string environment, Guid contactId, CancellationToken cancellationToken)
    {
        const string Files = "portaqor.temporary_file WHERE environment = $1 AND contact_id = $2";
        if ((await ReadIdsAsync($"SELECT id FROM {Files}", environment, contactId, cancellationToken)).Count == 0) return false;
        await ReadIdsAsync("UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE environment = $1 AND contact_id = $2 RETURNING id", environment, contactId, cancellationToken);
        // The sweep of the module Files knows where the content is. When a running service has its lock, that service deletes it.
        foreach (var task in tasks.Where(task => task.Lock == AdvisoryLocks.FileSweep)) await task.RunBatchAsync(cancellationToken);
        return (await ReadIdsAsync($"SELECT id FROM {Files}", environment, contactId, cancellationToken)).Count > 0;
    }

    /// <returns>False when a new job or file has appeared.</returns>
    private async Task<bool> TryEraseAsync(AuditEntry entry, Guid contactId, CancellationToken cancellationToken)
    {
        var work = units.Begin();
        foreach (var sql in Erasure) work.Add(WorkPhase.Write, sql, Key(entry.Environment, contactId));
        work.Add(WorkPhase.Write, PresenceWriter.LockStatement, []);
        work.Add(WorkPhase.Write, EraseDetails, Key(entry.Environment, contactId));
        work.Add(WorkPhase.Write, ErasePresence, [.. Key(entry.Environment, contactId), Parameters.Texts(PresenceSweep.Announcing(registrations))]);
        // After the calls holding a lease have committed their last changes.
        work.Add(WorkPhase.Write, $"""
            UPDATE portaqor.conversation_control SET reason = 'Erased',
                   scope_key = CASE WHEN {ContactKey} THEN 'erased' ELSE scope_key END
             WHERE (environment, site, id) IN (
                SELECT environment, site, id FROM portaqor.conversation
                 WHERE environment = $1 AND ($2 = ANY(contacts) OR {ContactKey}) ORDER BY id FOR UPDATE)
            """, Key(entry.Environment, contactId));
        work.Add(WorkPhase.Write, $"""
            DELETE FROM portaqor.conversation_control
             WHERE environment = $1 AND ended_at IS NOT NULL AND ($2 = ANY(recipients) OR contact_id = $2 OR {ContactKey})
            """, Key(entry.Environment, contactId));
        work.Add(WorkPhase.Write, $"DELETE FROM portaqor.conversation_change WHERE environment = $1 AND ({ContactKey})",
            Key(entry.Environment, contactId));
        work.Add(WorkPhase.Write, $"DELETE FROM portaqor.conversation WHERE environment = $1 AND ($2 = ANY(contacts) OR {ContactKey})",
            Key(entry.Environment, contactId));
        work.Ring(Hints.Event);
        // No instance may keep what it had read about the contact.
        work.Ring($"{Hints.Access}contact/{entry.Environment}/{contactId:D}");
        audit.AddComplete(work, entry, AuditOutcome.Succeeded, []);
        work.Ring(Hints.Log);
        // Erasing twice changes nothing, and the entry is stored once.
        work.VerifyWith((_, _) => Task.FromResult(false));
        try
        {
            await work.CommitAsync(cancellationToken);
            return true;
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Conflict)
        {
            return false;
        }
    }

    private async Task<List<Guid>> ReadIdsAsync(string sql, string environment, Guid contactId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(Key(environment, contactId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids;
    }
}
