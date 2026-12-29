using Npgsql;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>
/// One row in every table that can hold something about a contact, and in all others with a retention time. Every text that a page, system or handler can
/// choose has the marker in it.
/// </summary>
internal static class SampleRows
{
    private const string Insert = """
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, finished_at, reference, context, input, result, progress)
        VALUES ($1, $2, 'site', 'type', 1, 'contact', $3, 'succeeded', now(), $4, to_jsonb($4::text), to_jsonb($4::text), to_jsonb($4::text), to_jsonb($4::text));
        INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) VALUES ($1, 'step', 1, to_jsonb($4::text), 1);
        INSERT INTO portaqor.created_row (environment, row_table, row_id, job_id) VALUES ($2, 'smp_case', $1, $1), ($2, 'contact', $3, $1);
        INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, contact_id) VALUES ($1, 'input', to_jsonb($4::text), 'contact', $3);
        INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail) VALUES ($1, 'started', 1, to_jsonb($4::text));
        INSERT INTO portaqor.schedule_run (environment, site, name, due_at, outcome) VALUES ($2, 'site', $1::text, now(), 'started');
        INSERT INTO portaqor.request_key (key_hash, environment, site, contact_id, operation, content_hash, owner, state, deadline_at, result, reference)
        VALUES (sha256($1::text::bytea), $2, 'site', $3, 'operation', '', gen_random_uuid(), 'done', now(), to_jsonb($4::text), $4);
        INSERT INTO portaqor.counter (key_hash, window_start, hits, expires_at) VALUES (sha256($1::text::bytea), now(), 1, now() + interval '1 hour');
        INSERT INTO portaqor.event (environment, site, topic, kind, contact_id, payload) VALUES ($2, 'site', $2 || '/site/contact/' || $3::uuid, 'message', $3, to_jsonb($4::text));
        INSERT INTO portaqor.event (environment, site, topic, kind, payload) VALUES ($2, 'site', $2 || '/site/contact/' || $3::uuid, 'message', to_jsonb($4::text));
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload) VALUES ($2, 'site', $2 || '/site/job/' || $1::uuid, 'job', $1::uuid::text, to_jsonb($4::text));
        INSERT INTO portaqor.shared_state (environment, site, name, scope_key, entry_key, owner, value, expires_at)
        VALUES ($2, 'site', 'typing', 'case/' || $1::uuid, 'entry', 'contact:' || $3::uuid, to_jsonb($4::text), now() + interval '1 hour'),
               ($2, 'site', 'typing', 'case/' || $1::uuid, $3::uuid::text, 'system:s', to_jsonb($4::text), now() + interval '1 hour'),
               ($2, 'site', 'draft', 'contact/' || $3::uuid, $1::uuid::text, 'system:s', to_jsonb($4::text), now() + interval '1 hour');
        INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
        VALUES ($2, 'site', 'form', $1::uuid::text, $3, $1, now() + interval '30 seconds');
        INSERT INTO portaqor.live_presence_detail (environment, site, scope, scope_key, contact_id, page_id, details, set_at, expires_at)
        VALUES ($2, 'site', 'form', $1::uuid::text, $3, $1, to_jsonb($4::text), now(), now() + interval '30 seconds');
        INSERT INTO portaqor.exclusive_lock (environment, key_hash, name, site, call_id, until, originator_kind, contact_id, reference)
        VALUES ($2, sha256($1::text::bytea), 'order', 'site', $1, now() + interval '30 seconds', 'contact', $3, $1::uuid::text);
        INSERT INTO portaqor.notification (id, environment, site, originator_kind, contact_id, message_type, scope, scope_key, contacts, payload)
        VALUES ($1, $2, 'site', 'contact', $3, 'notice', 'form', $1::uuid::text, ARRAY[$3::uuid], to_jsonb($4::text));
        INSERT INTO portaqor.notification_receipt (notification_id, environment, site, contact_id, lease, lease_until)
        VALUES ($1, $2, 'site', $3, gen_random_uuid(), now() + interval '30 seconds');
        INSERT INTO portaqor.incoming_event (key_hash, environment, site, caller, event, event_id, contact_id, job_id, reference)
        VALUES (sha256($1::text::bytea), $2, 'site', 'caller', 'event', $1::uuid::text, $3, $5, $1::uuid::text);
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, finished_at, reference, input)
        VALUES ($5, $2, 'site', 'hook:caller/event', 1, 'system', 'caller', 'succeeded', now(), $4, to_jsonb($4::text));
        INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, contact_id, body, job_id) VALUES ($1, $2, 'site', 'endpoint', 'type', $3, $4, $6);
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, finished_at, reference, record_table, record_id, input)
        VALUES ($6, $2, 'site', 'webhook:endpoint', 1, 'system', 'portaqor', 'succeeded', now(), $4, NULL, NULL, to_jsonb($4::text)),
               ($7, $2, 'site', 'type', 1, 'system', 'caller', 'succeeded', now(), $4, 'contact', $3, to_jsonb($4::text));
        INSERT INTO portaqor.temporary_file (id, environment, site, contact_id, owner_key, name, content_type, reserved_bytes, delete_after)
        VALUES ($1, $2, 'site', $3, $3::uuid::text, $4, 'text/plain', 1, now() + interval '1 hour');
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, operation, record_table, record_id, reference, due_at, detail)
        VALUES ($1, $2, 'site', 'contact', $3, 'operation x', 'smp_case', $1, 'ABCD-EFGH', now(), to_jsonb($4::text)),
               ($5, $2, 'site', 'staff', NULL, 'operation x', 'contact', $3, 'ABCD-EFGH', now(), to_jsonb($4::text));
        INSERT INTO portaqor.request_problem (id, environment, site, operation, originator_kind, contact_id, code, status, reason, record_table, record_id, duration_ms, reference)
        VALUES ($1, $2, 'site', 'operation', 'contact', $3, 'denied', 403, $4, NULL, NULL, 1, $4),
               ($5, $2, 'site', 'operation', 'system', NULL, 'denied', 403, $4, 'contact', $3, 1, $4);
        INSERT INTO portaqor.refusal_count (hour, environment, site, reason, calls) VALUES (now(), $2, 'site', $1::uuid::text, 1);
        INSERT INTO portaqor.log_entry (at, environment, site, contact_id, job_id, level, category, event_id, message)
        VALUES (now(), $2, 'site', $3, NULL, 2, 'c', 1, $4), (now(), $2, 'site', NULL, $1, 2, 'c', 1, $4);
        INSERT INTO portaqor.log_switch (id, environment, kind, contact_id, created_by, expires_at) VALUES ($1, $2, 'contact', $3, 'command', now() + interval '1 hour');
        INSERT INTO portaqor.staff_session (key_hash, tenant_id, object_id, display_name, role, expires_at)
        VALUES (sha256($1::text::bytea), $1, $1, 'Staff', 'viewer', now() + interval '1 hour');
        INSERT INTO portaqor.instance (id, name, version, roles) VALUES ($1, 'machine', '1', '{Api}')
        """;

    /// <summary>Returns the ID of the contact's own job, which is also in the keys of the other rows.</summary>
    public static async Task<Guid> InsertAsync(TestDatabase test, string environment, Guid contact, string marker)
    {
        var id = Guid.CreateVersion7();
        object[] values = [id, environment, contact, marker, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];
        await using var connection = await test.Database.OpenAsync(TestContext.Current.CancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var statement in Insert.Split(";\n"))
        {
            // Each statement has its own numbers.
            var command = new NpgsqlBatchCommand();
            var used = new List<int>();
            command.CommandText = System.Text.RegularExpressions.Regex.Replace(statement, @"\$(\d)", match =>
            {
                var index = match.Value[1] - '1';
                if (!used.Contains(index)) used.Add(index);
                return $"${used.IndexOf(index) + 1}";
            });
            foreach (var index in used) command.Parameters.Add(new NpgsqlParameter { Value = values[index] });
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return id;
    }
}
