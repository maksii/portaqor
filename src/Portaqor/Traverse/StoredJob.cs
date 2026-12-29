using System.Text.Json;
using Npgsql;
using Portaqor.Definitions;

namespace Portaqor.Traverse;

/// <summary>What a rule needs to know about a job and what a page may see. Both come in one round trip, so check the rule before anything leaves.</summary>
internal sealed record StoredJob
{
    private const int AccessColumnCount = 15;

    /// <summary>$1 is how long a visitor's key opens a finished job.</summary>
    private const string AccessColumns = """
        id, site, job_type, job_version, originator_kind, contact_id, originator_name, public_key_hash, record_table, record_id,
        state, finished_at IS NOT NULL AS finished, coalesce(finished_at < now() - $1, false) AS key_ended,
        (context->>'publicStart')::boolean AS public_start,
        CASE WHEN finished_at IS NOT NULL THEN 'ended' WHEN cancel_closed_at IS NOT NULL THEN 'closed' WHEN cancel_requested_at IS NOT NULL THEN 'requested' END AS cancel
        """;

    /// <summary>
    /// Only a page read or list needs the progress, result and timeline. The text of a <see cref="PermanentJobException"/>, the messages of refused
    /// fields, and the reason and details that a handler names are all that a page sees of an exception, so they have names of their own in the timeline.
    /// </summary>
    private const string Columns = $"""
        {AccessColumns}, revision, percent, step, progress, result, item_failures, wait_name, {WaitsUntil} AS wait_deadline, error_code, reference,
        ended.detail->>'message' AS message, ended.detail->'fields' AS fields, discarded_at IS NOT NULL AS discarded,
        ended.detail->'failure'->>'reason' AS reason, ended.detail->'failure'->'details' AS details, ended.detail->'failure' ? 'detailsOmitted' AS details_omitted
        """;

    /// <summary>When a wait ends, whether the job then fails or goes on.</summary>
    public const string WaitsUntil = "CASE WHEN wait_deadline = 'infinity' THEN wait_continue_at ELSE wait_deadline END";

    /// <summary>Beside the jobs, for the reason of a failure.</summary>
    private const string Ended = """
        LEFT JOIN LATERAL (
            SELECT t.detail FROM portaqor.job_timeline t
             WHERE job.state IN ('failed', 'denied') AND t.job_id = job.id AND t.kind <> 'resubmitted' ORDER BY t.seq DESC LIMIT 1) ended ON true
        """;

    /// <summary>$2 job IDs, $3 environment.</summary>
    private const string OfIds = "WHERE id = ANY ($2::uuid[]) AND environment = $3";

    public const string ById = $"SELECT {Columns} FROM portaqor.job {Ended} {OfIds}";

    public const string ForAccess = $"SELECT {AccessColumns} FROM portaqor.job {OfIds}";

    /// <summary>
    /// $2 environment, $3 site, $4 type and $5 key. A repeat start first needs the watch decision.
    /// A null ID means there are unchecked jobs from older instances and no known match.
    /// </summary>
    public const string Single = $"""
        SELECT {AccessColumns}
          FROM (
            SELECT id FROM portaqor.job WHERE environment = $2 AND site = $3 AND job_type = $4 AND single_key = $5 AND finished_at IS NULL
            UNION ALL
            SELECT NULL WHERE EXISTS (
                SELECT 1 FROM portaqor.job WHERE environment = $2 AND site = $3 AND job_type = $4 AND finished_at IS NULL AND NOT single_checked)
             ORDER BY id NULLS LAST LIMIT 1
          ) found LEFT JOIN portaqor.job USING (id)
        """;

    /// <summary>Only after Watch. Compare the typed input and the upload metadata in place, without reading the first file again.</summary>
    public const string SameInput = """
        SELECT EXISTS (
            SELECT 1 FROM portaqor.job j
             WHERE j.id = $1 AND j.input = $2 AND (
                 (j.file_id IS NULL AND $3::text IS NULL)
                 OR EXISTS (
                     SELECT 1 FROM portaqor.temporary_file f
                      WHERE f.id = j.file_id AND f.job_id = j.id AND f.environment = j.environment AND f.site = j.site
                        AND f.name = $3 AND f.sha256 = $4 AND f.size_bytes = $5)))
        """;

    /// <summary>$5 type, $6 table and $7 ID of the record. Null does not limit the list.</summary>
    private const string Filter = "($5::text IS NULL OR job_type = $5) AND ($6::text IS NULL OR (record_table = $6 AND record_id = $7::uuid))";

    /// <summary>
    /// $2 environment, $3 site, $4 contact, for $5 to $7 see <see cref="Filter"/>, $8 only unfinished ones. Unfinished jobs and those of the last day, newest first. It reads at most 50 finished ones, however
    /// many the contact has.
    /// </summary>
    public const string OfContact = $"""
        SELECT {Columns}
          FROM (
            (SELECT * FROM portaqor.job
              WHERE environment = $2 AND site = $3 AND contact_id = $4 AND finished_at IS NULL AND {Filter}
              ORDER BY id DESC LIMIT 50)
            UNION ALL
            (SELECT * FROM portaqor.job
              WHERE environment = $2 AND site = $3 AND contact_id = $4 AND finished_at > now() - interval '24 hours' AND NOT $8 AND {Filter}
              ORDER BY finished_at DESC LIMIT 50)) job
          {Ended}
         ORDER BY id DESC
         LIMIT 50
        """;

    public required Guid Id { get; init; }

    public required string Site { get; init; }

    public required string Type { get; init; }

    public required int Version { get; init; }

    public required Originator Originator { get; init; }

    /// <summary>Only for the job of a visitor.</summary>
    public required byte[]? VisitorKeyHash { get; init; }

    /// <summary>The job ended so long ago that its key opens nothing any more.</summary>
    public required bool KeyEnded { get; init; }

    public required bool? PublicStart { get; init; }

    public required RowReference? Record { get; init; }

    public required string State { get; init; }

    public required bool IsFinished { get; init; }

    /// <summary>Why it is no use to cancel the job: <c>ended</c>, <c>requested</c>, or <c>closed</c> by the job itself. Null: it can be cancelled.</summary>
    public required string? CancelState { get; init; }

    /// <summary>What a page may see. Undefined for access checks.</summary>
    public required JsonElement Wire { get; init; }

    public static StoredJob Read(NpgsqlDataReader reader, Registrations registrations)
    {
        var type = reader.GetString(2);
        var state = reader.GetString(10);
        var isFinished = reader.GetBoolean(11);
        return new StoredJob
        {
            Id = reader.GetGuid(0),
            Site = reader.GetString(1),
            Type = type,
            Version = reader.GetInt32(3),
            Originator = ReadOriginator(reader, 4),
            VisitorKeyHash = reader.Get<byte[]>(7),
            KeyEnded = reader.GetBoolean(12),
            PublicStart = reader.IsDBNull(13) ? null : reader.GetBoolean(13),
            Record = reader.Get<string>(8) is { } table ? new RowReference(table, reader.GetGuid(9)) : null,
            State = state,
            IsFinished = isFinished,
            CancelState = reader.Get<string>(14),
            Wire = reader.FieldCount > AccessColumnCount ? WriteWire(reader, state, isFinished, registrations.Jobs.GetValueOrDefault(type)?.FailureDisclosure ?? FailureDisclosure.CodeOnly) : default,
        };
    }

    /// <summary>From three columns: kind, contact, name.</summary>
    public static Originator ReadOriginator(NpgsqlDataReader reader, int ordinal) => new(
        reader.GetString(ordinal) switch
        {
            "contact" => OriginatorKind.Contact,
            "visitor" => OriginatorKind.Visitor,
            "schedule" => OriginatorKind.Schedule,
            "system" => OriginatorKind.System,
            var kind => throw new InvalidOperationException($"'{kind}' is no originator."),
        },
        reader.IsDBNull(ordinal + 1) ? null : reader.GetGuid(ordinal + 1),
        reader.Get<string>(ordinal + 2));

    private static JsonElement WriteWire(NpgsqlDataReader reader, string state, bool isFinished, FailureDisclosure disclosure)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", reader.GetGuid(0));
            writer.WriteString("type", reader.GetString(2));
            WriteRecord(writer, reader);
            writer.WriteString("state", state);
            writer.WriteNumber("version", reader.GetInt32(AccessColumnCount));
            if (!reader.IsDBNull(AccessColumnCount + 1)) writer.WriteNumber("percent", reader.GetInt16(AccessColumnCount + 1));
            Text("step", AccessColumnCount + 2);
            Json("data", AccessColumnCount + 3);
            Json("result", AccessColumnCount + 4);
            if (disclosure == FailureDisclosure.Full) Json("failures", AccessColumnCount + 5);
            Text("waitingFor", AccessColumnCount + 6);
            if (!reader.IsDBNull(AccessColumnCount + 7)) writer.WriteString("deadline", reader.GetFieldValue<DateTimeOffset>(AccessColumnCount + 7));
            // The code of an attempt that is repeated would look like an end.
            if (isFinished) Text("code", AccessColumnCount + 8);
            // The registration can have become stricter since this job finished.
            if (disclosure == FailureDisclosure.Full)
            {
                Text("message", AccessColumnCount + 10);
                Json("fields", AccessColumnCount + 11);
            }

            if (reader.GetBoolean(AccessColumnCount + 12)) writer.WriteBoolean("discarded", true);
            if (disclosure != FailureDisclosure.CodeOnly) Text("reason", AccessColumnCount + 13);
            if (disclosure == FailureDisclosure.Full)
            {
                Json("details", AccessColumnCount + 14);
                if (!reader.IsDBNull(AccessColumnCount + 15) && reader.GetBoolean(AccessColumnCount + 15)) writer.WriteBoolean("detailsOmitted", true);
            }
            writer.WriteString("reference", reader.GetString(AccessColumnCount + 9));
            writer.WriteEndObject();

            void Text(string name, int ordinal)
            {
                if (reader.Get<string>(ordinal) is { } text) writer.WriteString(name, text);
            }

            void Json(string name, int ordinal)
            {
                if (reader.Get<byte[]>(ordinal) is not { } json) return;
                writer.WritePropertyName(name);
                writer.WriteRawValue(json, skipInputValidation: true);
            }
        }

        // The result of a handler can already have the depth that the usual options allow.
        using var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), new JsonDocumentOptions { MaxDepth = 64 });
        return document.RootElement.Clone();
    }

    private static void WriteRecord(Utf8JsonWriter writer, NpgsqlDataReader reader)
    {
        if (reader.Get<string>(8) is { } table)
        {
            writer.WriteStartObject("record");
            writer.WriteString("table", table);
            writer.WriteString("id", reader.GetGuid(9));
            writer.WriteEndObject();
        }
    }
}
