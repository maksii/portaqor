using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>
/// One of everything that the lists show. Content that staff must never see contains <see cref="Payload"/>, and every text that somebody else wrote
/// contains <see cref="Markup"/>.
/// </summary>
internal static class StoredWorld
{
    public const string Payload = "PAYLOAD-7f3a";
    public const string Markup = "<img src=x onerror=alert(1)>";
    public const string Trace = "0af7651916cd43dd8448eb211c80319c";

    public static readonly Guid Contact = new("0c000000-0000-4000-8000-000000000001");
    public static readonly Guid Failed = Id(1), Running = Id(2), Waiting = Id(3), Queued = Id(4), Succeeded = Id(5), Sending = Id(6), Received = Id(7), LastRun = Id(8);
    /// <summary>A staff member with one session.</summary>
    public static readonly Guid Colleague = new("5aff0000-0000-4000-8000-000000000009");
    public static readonly Guid Delivery = new("01900000-0000-7000-9000-000000000001");
    public static readonly Guid Case = new("ca5e0000-0000-4000-8000-000000000001");

    /// <summary>In this order the later ones are newer.</summary>
    public static Guid Id(int number) => new($"01900000-0000-7000-8000-{number:D12}");

    public static async Task AddAsync(NpgsqlDataSource source, IServiceProvider? services = null)
    {
        await source.ExecuteAsync(Sql);
        if (services is not null)
        {
            var schedule = services.GetRequiredService<Registrations>().Schedules["nightly"];
            await source.ExecuteAsync("UPDATE portaqor.schedule SET definition_hash = $1 WHERE name = 'nightly'", ScheduleRunner.Hash(schedule));
            await source.ExecuteAsync(
                """
                INSERT INTO portaqor.staff_session (key_hash, tenant_id, object_id, display_name, role, expires_at)
                VALUES (sha256('colleague'), $1, $2, $3, 'admin', now() + interval '7 hours')
                """,
                Guid.Parse(services.GetRequiredService<PortaqorSettings>().Admin!.TenantId), Colleague, $"Cleo Colleague {Markup}");
        }
    }

    // Only constants of this class.
    private static readonly string Sql =
        $$$"""
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, attempt, failures, percent, step, progress,
                created_at, started_at, finished_at, error_code, reference, trace_id, record_table, record_id, context, input, result)
        VALUES ('{{{Failed}}}', 'main', 'customers', 'import', 1, 'contact', '{{{Contact}}}', 'failed', 5, 5, 40, 'Row 12 {{{Markup}}}', '{"note":"{{{Payload}}}"}',
                now() - interval '2 hours', now() - interval '119 minutes', now() - interval '100 minutes', 'failed', 'FA1K-ED01', '{{{Trace}}}', 'smp_case', '{{{Case}}}',
                '{"information":{"page":"{{{Payload}}}"}}', '{"text":"{{{Payload}}}"}', NULL);
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, attempt, worker_id, lease_until, percent, step, created_at, started_at, reference, input)
        VALUES ('{{{Running}}}', 'main', 'customers', 'import', 1, 'contact', '{{{Contact}}}', 'running', 1, '{{{Id(90)}}}', now() + interval '1 minute', 65, 'Reading rows', now() - interval '5 minutes', now() - interval '4 minutes', 'RVNN-1NG1', '{"text":"{{{Payload}}}"}');
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, wait_name, wait_deadline, created_at, started_at, reference, input)
        VALUES ('{{{Waiting}}}', 'main', 'customers', 'import', 1, 'contact', '{{{Contact}}}', 'waiting', 'approval', now() + interval '2 days', now() - interval '1 day', now() - interval '1 day', 'WA1T-1NG1', '{"text":"{{{Payload}}}"}');
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, created_at, reference, input)
        VALUES ('{{{Queued}}}', 'main', 'customers', 'old.type', 1, 'system', 'erp', 'queued', now() - interval '1 minute', 'QVEV-ED01', '{"text":"{{{Payload}}}"}');
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, attempt, created_at, started_at, finished_at, reference, input, result)
        VALUES ('{{{Succeeded}}}', 'main', 'customers', 'import', 1, 'contact', '{{{Contact}}}', 'succeeded', 1, now() - interval '3 days', now() - interval '3 days', now() - interval '3 days' + interval '42 seconds', 'D0NE-0001', '{"text":"{{{Payload}}}"}', '{"rows":"{{{Payload}}}"}');
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, attempt, failures, max_failures, created_at, started_at, finished_at, reference, input)
        VALUES ('{{{Sending}}}', 'main', 'customers', 'webhook:erp', 1, 'system', 'webhook', 'failed', 10, 10, 10, now() - interval '4 days', now() - interval '4 days', now() - interval '1 day', 'WEBH-0001', '{"id":"{{{Payload}}}"}');
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, created_at, finished_at, reference)
        VALUES ('{{{Received}}}', 'main', 'customers', 'hook:erp:order', 1, 'system', 'erp', 'succeeded', now() - interval '6 hours', now() - interval '6 hours', 'H00K-0001'),
               ('{{{LastRun}}}', 'main', 'customers', 'import', 1, 'schedule', 'nightly', 'succeeded', now() - interval '9 hours', now() - interval '9 hours', 'N1GH-0001');

        INSERT INTO portaqor.job_timeline (job_id, at, kind, attempt, duration_ms, detail)
        VALUES ('{{{Failed}}}', now() - interval '119 minutes', 'started', 1, NULL, NULL),
               ('{{{Failed}}}', now() - interval '118 minutes', 'attempt_failed', 1, 5310, '{"code":"unavailable"}'),
               ('{{{Failed}}}', now() - interval '100 minutes', 'failed', 5, 1200, '{"code":"failed","reason":"Row 12 is broken {{{Markup}}}"}');
        INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) VALUES ('{{{Failed}}}', 'load', 1, '{"rows":"{{{Payload}}}"}', 840);
        INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, contact_id) VALUES ('{{{Failed}}}', 'approval', '{"text":"{{{Payload}}}"}', 'contact', '{{{Contact}}}');
        INSERT INTO portaqor.log_entry (at, environment, site, contact_id, reference, job_id, attempt, level, category, event_id, message, exception)
        VALUES (now() - interval '100 minutes', 'main', 'customers', '{{{Contact}}}', 'FA1K-ED01', '{{{Failed}}}', 5, 4, 'Sample.Import', 7, 'The import stopped at row 12 {{{Markup}}}', 'System.FormatException: Not a number {{{Markup}}}' || chr(10) || '   at Sample.Import.Parse()'),
               (now() - interval '30 minutes', 'main', 'customers', '{{{Contact}}}', 'DEN1-ED01', NULL, NULL, 3, 'Portaqor.Threshold', 3, 'Denied: the case belongs to another account', NULL);

        INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, contact_id, code, status, rule, reason, record_table, record_id, duration_ms, timing, reference, trace_id)
        VALUES ('{{{Id(20)}}}', now() - interval '30 minutes', 'main', 'customers', 'operation case.update', 'contact', '{{{Contact}}}', 'denied', 403, 'Baseline', 'No permission reaches this record {{{Markup}}}', 'smp_case', '{{{Case}}}', 87,
                '{"authorization":61,"dataverse":14}', 'DEN1-ED01', '{{{Trace}}}');
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, operation, record_table, record_id, rule, roles, reference, job_id, intended_at, due_at, outcome, outcome_at, detail)
        VALUES ('{{{Id(30)}}}', 'main', 'customers', 'contact', '{{{Contact}}}', 'operation case.update', 'smp_case', '{{{Case}}}', 'Baseline', '{Customer,Approver}', 'AVD1-T001', NULL, now() - interval '1 hour', now() - interval '1 hour', 'succeeded', now() - interval '1 hour', '{"notes":["Priority raised {{{Markup}}}"]}'),
               ('{{{Id(31)}}}', 'main', 'customers', 'contact', '{{{Contact}}}', 'job import', NULL, NULL, 'SignedIn', '{}', 'FA1K-ED01', '{{{Failed}}}', now() - interval '2 hours', now() - interval '1 hour', NULL, NULL, NULL);

        INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, contact_id, body, job_id, tries, last_status, last_error, last_try_at, created_at)
        VALUES ('{{{Delivery}}}', 'main', 'customers', 'erp', 'order.changed', '{{{Contact}}}', '{"number":"{{{Payload}}}"}', '{{{Sending}}}', 10, 503, 'Service unavailable {{{Markup}}}', now() - interval '1 day', now() - interval '4 days');
        INSERT INTO portaqor.webhook_endpoint (environment, site, name, failing_since, failures, paused_at) VALUES ('main', 'customers', 'erp', now() - interval '4 days', 24, now() - interval '1 day');
        INSERT INTO portaqor.incoming_event (key_hash, environment, site, caller, event, event_id, contact_id, job_id, reference, duplicates, received_at)
        VALUES ('\x01', 'main', 'customers', 'erp', 'order', 'evt-1 {{{Markup}}}', '{{{Contact}}}', '{{{Received}}}', 'H00K-0001', 2, now() - interval '6 hours');
        INSERT INTO portaqor.schedule (environment, site, name, definition_hash, cron, time_zone, next_due_at, last_job_id)
        VALUES ('main', 'customers', 'nightly', '\x01', '0 2 * * *', 'Europe/Berlin', now() + interval '9 hours', '{{{LastRun}}}')
        ON CONFLICT (environment, site, name) DO UPDATE SET last_job_id = excluded.last_job_id;
        INSERT INTO portaqor.refusal_count (hour, environment, site, reason, calls) VALUES (date_trunc('hour', now()), 'main', 'customers', 'token', 1234);
        INSERT INTO portaqor.temporary_file (id, environment, site, contact_id, owner_key, slot, name, content_type, reserved_bytes, size_bytes, completed_at, delete_after)
        VALUES ('{{{Id(40)}}}', 'main', 'customers', '{{{Contact}}}', '{{{Contact}}}', 3, '{{{Payload}}} {{{Markup}}}.csv', 'text/csv {{{Markup}}}', 2097152, 1835008, now(), now() + interval '1 day');
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, payload) VALUES ('main', 'customers', 'main/customers/job/x', 'job', 'x', '{"data":"{{{Payload}}}"}');
        INSERT INTO portaqor.shared_state (environment, site, name, scope_key, entry_key, owner, value, expires_at) VALUES ('main', 'customers', 'presence', 'case/1', 'a', 'system:erp', '{"text":"{{{Payload}}}"}', now() + interval '1 hour');
        INSERT INTO portaqor.log_switch (id, environment, kind, value, created_by, expires_at) VALUES ('{{{Id(50)}}}', NULL, 'operation', 'case.update', 'command', now() + interval '40 minutes');
        INSERT INTO portaqor.instance (id, name, version, roles, job_slots, health, started_at, seen_at)
        VALUES ('{{{Id(90)}}}', 'worker-1', '1.0.0', '{Worker}', 8, '{"dataverse":{"available":0,"dataverse.main.jobs.limit":52,"dataverse.main.jobs.running":7,"dataverse.main.jobs.remaining_requests":5312},"postgresql":{"available":1}}', now() - interval '3 days', now());
        """;
}
