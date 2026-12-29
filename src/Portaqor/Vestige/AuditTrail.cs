using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Vestige;

/// <inheritdoc cref="IAuditTrail"/>
internal sealed class AuditTrail(IRedactor redactor) : IAuditTrail
{
    public void AddIntention(UnitOfWork work, AuditEntry entry, RequestKey? key = null) => work.Add(
        WorkPhase.Write,
        // The claim of the key can be sent again, so the same entry may already be there.
        """
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, originator_name, operation, record_table,
            record_id, rule, roles, reference, job_id, is_start, due_at)
        SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, now() + $15
         WHERE $16::bytea IS NULL OR EXISTS (SELECT 1 FROM portaqor.request_key WHERE key_hash = $16 AND owner = $17::uuid)
        ON CONFLICT (id) DO NOTHING
        """,
        [
            .. Values(entry),
            Value(NpgsqlDbType.Interval, entry.Due),
            Value(NpgsqlDbType.Bytea, key?.Hash),
            Value(NpgsqlDbType.Uuid, key?.Owner),
        ]);

    public void AddOutcome(UnitOfWork work, Guid id, string outcome, IReadOnlyList<string> notes) => work.Add(
        WorkPhase.Write,
        """
        UPDATE portaqor.audit_entry SET outcome = $2, outcome_at = clock_timestamp(), detail = CASE WHEN erased_at IS NULL THEN $3::jsonb END
         WHERE id = $1 AND outcome IS NULL
        """,
        [Value(NpgsqlDbType.Uuid, id), Value(NpgsqlDbType.Text, outcome), Detail(notes)]);

    public void AddComplete(UnitOfWork work, AuditEntry entry, string outcome, IReadOnlyList<string> notes) => work.Add(
        WorkPhase.Write,
        """
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, originator_name, operation, record_table,
            record_id, rule, roles, reference, job_id, is_start, due_at, outcome, outcome_at, detail)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, now(), $15, clock_timestamp(), $16)
        ON CONFLICT (id) DO NOTHING
        """,
        [.. Values(entry), Value(NpgsqlDbType.Text, outcome), Detail(notes)]);

    private IEnumerable<NpgsqlParameter> Values(AuditEntry entry) =>
    [
        Value(NpgsqlDbType.Uuid, entry.Id),
        Value(NpgsqlDbType.Text, entry.Environment),
        Value(NpgsqlDbType.Text, entry.Site),
        Value(NpgsqlDbType.Text, entry.OriginatorKind),
        Value(NpgsqlDbType.Uuid, entry.ContactId),
        Value(NpgsqlDbType.Text, entry.OriginatorName),
        Value(NpgsqlDbType.Text, entry.Work),
        Value(NpgsqlDbType.Text, entry.Record?.Table),
        Value(NpgsqlDbType.Uuid, entry.Record?.Id),
        Value(NpgsqlDbType.Text, entry.Rule),
        // Names of web roles come from Dataverse.
        Value(NpgsqlDbType.Array | NpgsqlDbType.Text, entry.Roles.Select(redactor.Redact).ToArray()),
        Value(NpgsqlDbType.Text, entry.Reference),
        Value(NpgsqlDbType.Uuid, entry.JobId),
        Value(NpgsqlDbType.Boolean, entry.IsStart),
    ];

    private NpgsqlParameter Detail(IReadOnlyList<string> notes) => Value(
        NpgsqlDbType.Jsonb, notes.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(new { notes = notes.Select(redactor.Redact) }));

    private static NpgsqlParameter Value(NpgsqlDbType type, object? value) => new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };
}
