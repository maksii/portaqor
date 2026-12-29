using Npgsql;

namespace Portaqor.Traverse;

/// <summary>A job that this instance owns now.</summary>
internal sealed record ClaimedJob
{
    /// <summary>What a claim returns, in the order of <see cref="Read"/>.</summary>
    public const string Columns = """
        id, environment, site, job_type, job_version, originator_kind, contact_id, originator_name, attempt, failures, max_failures,
        deferrals, cancel_requested_at IS NOT NULL AS cancel_requested, reference, trace_id, record_table, record_id, file_id, context, input,
        public_key_hash, resubmitted_from IS NOT NULL AS is_resubmission, single_checked, created_at, lock_checked
        """;

    public required Guid Id { get; init; }

    public required string Environment { get; init; }

    public required string Site { get; init; }

    public required string Type { get; init; }

    public required int Version { get; init; }

    public required Originator Originator { get; init; }

    public required int Attempt { get; init; }

    /// <summary>Failed attempts before this one.</summary>
    public required int Failures { get; init; }

    public required int MaxFailures { get; init; }

    public required int Deferrals { get; init; }

    public required bool IsCancelRequested { get; init; }

    public required string Reference { get; init; }

    public required string? TraceId { get; init; }

    public required RowReference? Record { get; init; }

    public required Guid? FileId { get; init; }

    public required StoredContext Context { get; init; }

    public required byte[] Input { get; init; }

    public required byte[]? VisitorKeyHash { get; init; }

    public required bool IsResubmission { get; init; }

    /// <summary>False: nobody has looked yet whether another job has its key of <c>OneAtATime</c>.</summary>
    public required bool IsSingleChecked { get; init; }

    /// <summary>The same for the lock of <c>Exclusive</c>.</summary>
    public required bool IsLockChecked { get; init; }

    /// <summary>When the job was stored, the same in every attempt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    public static ClaimedJob Read(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        Environment = reader.GetString(1),
        Site = reader.GetString(2),
        Type = reader.GetString(3),
        Version = reader.GetInt32(4),
        Originator = StoredJob.ReadOriginator(reader, 5),
        Attempt = reader.GetInt32(8),
        Failures = reader.GetInt32(9),
        MaxFailures = reader.GetInt32(10),
        Deferrals = reader.GetInt32(11),
        IsCancelRequested = reader.GetBoolean(12),
        Reference = reader.GetString(13),
        TraceId = reader.Get<string>(14),
        Record = reader.Get<string>(15) is { } table ? new RowReference(table, reader.GetGuid(16)) : null,
        FileId = reader.IsDBNull(17) ? null : reader.GetGuid(17),
        Context = StoredContext.Read(reader.GetFieldValue<byte[]>(18)),
        Input = reader.Get<byte[]>(19) ?? [],
        VisitorKeyHash = reader.Get<byte[]>(20),
        IsResubmission = reader.GetBoolean(21),
        IsSingleChecked = reader.GetBoolean(22),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(23),
        IsLockChecked = reader.GetBoolean(24),
    };
}
