using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <summary>
/// The rows of temporary files: who owns one, how large it is, and when it ends. The content is in the slot that the row names, or in the
/// store that the host has registered. Singleton.
/// </summary>
internal sealed partial class TemporaryFiles(
    IDatabase database, WorkUnits units, PostgresFileStore slots, ITemporaryFileStore store, PortaqorSettings settings, ILogger<TemporaryFiles> logger)
{
    private const int SweepRows = 100;
    private static readonly TimeSpan CleaningTime = TimeSpan.FromSeconds(30);

    private bool UsesSlots => store is PostgresFileStore;

    /// <summary>Counts the file against all limits before its first byte is stored.</summary>
    /// <param name="call">Its originator owns the file.</param>
    /// <param name="file">With a new ID.</param>
    /// <param name="bytes">The most that the file can have.</param>
    /// <param name="isScanned">Nobody may use the file before <see cref="MarkCleanAsync"/>.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    /// <returns>The slot, or null when a store of the host has the content.</returns>
    public async Task<short?> ReserveAsync(CallState call, NewFile file, long bytes, bool isScanned, CancellationToken cancellationToken)
    {
        const long mb = 1024 * 1024;
        var limits = settings.Files;
        // All visitors together are one owner with a share of the site, because a visitor can make a new key for every call.
        var (owner, ownerBytes) = call.IsPublic
            ? ("public", limits.PerSiteMb * mb * settings.Limits.PublicCapacityPercent / 100)
            : (call.Originator.ContactId?.ToString("D") ?? OriginatorText.Of(call), limits.PerContactMb * mb);
        var (environment, site) = (call.Site.Environment.Name, call.Site.Name);
        short? slot = null;
        var work = units.Begin();
        work.Add(WorkPhase.Limit, "SELECT pg_advisory_xact_lock(1347375700, 3)", []);
        work.Add(
            WorkPhase.Limit,
            """
            SELECT portaqor.require(
                coalesce(sum(reserved_bytes), 0) + $4 <= $7
                AND coalesce(sum(reserved_bytes) FILTER (WHERE environment = $1 AND site = $2), 0) + $4 <= $6
                AND coalesce(sum(reserved_bytes) FILTER (WHERE environment = $1 AND site = $2 AND owner_key = $3), 0) + $4 <= $5
                AND count(*) FILTER (WHERE environment = $1 AND site = $2 AND owner_key = $3) < $8, 'PQ002')
              FROM portaqor.temporary_file
            """,
            [Text(environment), Text(site), Text(owner), Long(bytes), Long(ownerBytes), Long(limits.PerSiteMb * mb), Long(limits.TotalMb * mb), Long(limits.FilesPerContact)]);
        NpgsqlParameter[] row =
        [
            PostgresFileStore.Id(file.Id), Text(environment), Text(site), PostgresFileStore.Id(call.Originator.ContactId), Text(owner), Long(bytes), Text(file.Name),
            Text(file.ContentType), Text(isScanned ? "pending" : "none"),
        ];
        if (UsesSlots)
        {
            // SKIP LOCKED: a sweep can hold a free slot while it empties it, and reservations follow each other.
            work.Add(
                WorkPhase.Write,
                """
                WITH free AS (
                    SELECT slot FROM portaqor.temporary_file_slot WHERE file_id IS NULL ORDER BY slot LIMIT 1 FOR UPDATE SKIP LOCKED
                ), taken AS (
                    UPDATE portaqor.temporary_file_slot s SET file_id = $1 FROM free WHERE s.slot = free.slot RETURNING s.slot
                )
                INSERT INTO portaqor.temporary_file (id, environment, site, contact_id, owner_key, slot, reserved_bytes, name, content_type, scan,
                    delete_after)
                SELECT $1, $2, $3, $4, $5, slot, $6, $7, $8, $9, now() + interval '1 hour' FROM taken
                RETURNING slot
                """,
                row,
                async (reader, token) => slot = await reader.ReadAsync(token) ? reader.GetInt16(0) : null);
        }
        else
        {
            work.Add(
                WorkPhase.Write,
                """
                INSERT INTO portaqor.temporary_file (id, environment, site, contact_id, owner_key, reserved_bytes, name, content_type, scan,
                    delete_after)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, now() + interval '1 hour')
                """,
                row);
        }

        // After a lost answer: whether it was stored, and where.
        work.VerifyWith(async (connection, token) =>
        {
            await using var command = new NpgsqlCommand("SELECT slot FROM portaqor.temporary_file WHERE id = $1", connection) { Parameters = { PostgresFileStore.Id(file.Id) } };
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            slot = Slot(reader, 0);
            return true;
        });
        await call.CommitAsync(work, cancellationToken);
        if (UsesSlots && slot is null) throw new PortaqorException(ErrorCode.Unavailable, "No slot for a temporary file is free.") { RetryAfter = FileSweep.Pause };
        return slot;
    }

    /// <summary>Stores the content. When this throws, <see cref="DeleteAsync"/> removes what is there.</summary>
    public Task SaveAsync(Guid id, Stream content, CancellationToken cancellationToken) => store.SaveAsync(id, content, cancellationToken);

    /// <summary>The whole content is there. From now on only its real size counts against the limits.</summary>
    public async Task CompleteAsync(Guid id, short? slot, long size, byte[] hash, CancellationToken cancellationToken)
    {
        var isComplete = slot is { } used
            ? await slots.CompleteAsync(used, id, size, hash, cancellationToken)
            : await ChangeAsync(
                """
                UPDATE portaqor.temporary_file
                   SET size_bytes = $2, reserved_bytes = greatest($2, 1), sha256 = $3, completed_at = now()
                 WHERE id = $1 AND (completed_at IS NULL OR sha256 = $3) AND delete_after > now()
                RETURNING id
                """,
                [PostgresFileStore.Id(id), Long(size), new NpgsqlParameter<byte[]> { TypedValue = hash }],
                cancellationToken);
        if (!isComplete) throw new PortaqorException(ErrorCode.Unavailable, "Parts of a temporary file were lost while it was stored.");
    }

    public async Task MarkCleanAsync(Guid id, CancellationToken cancellationToken)
    {
        var isMarked = await ChangeAsync(
            "UPDATE portaqor.temporary_file SET scan = 'clean' WHERE id = $1 AND scan IN ('pending', 'clean') AND delete_after > now() RETURNING id",
            [PostgresFileStore.Id(id)], cancellationToken);
        if (!isMarked) throw new PortaqorException(ErrorCode.Unavailable, "A temporary file ended while it was scanned.");
    }

    /// <summary>
    /// Binds the file to the job that the same unit of work stores. Only now it lives as long as configured: a file without a job goes after
    /// an hour. A file that is incomplete, not clean, over or in another job lets the unit of work fail.
    /// </summary>
    public void Attach(UnitOfWork work, Guid id, Guid jobId) => work.Add(
        WorkPhase.Write,
        """
        WITH f AS (
            UPDATE portaqor.temporary_file SET job_id = $2, delete_after = created_at + $3
             WHERE id = $1 AND (job_id IS NULL OR job_id = $2) AND completed_at IS NOT NULL AND scan IN ('none', 'clean')
               AND delete_after > now()
         RETURNING 1
        )
        SELECT portaqor.require(EXISTS (SELECT 1 FROM f), 'PQ004')
        """,
        [PostgresFileStore.Id(id), PostgresFileStore.Id(jobId), new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = settings.Retention.TemporaryFiles }]);

    /// <summary>The file of a job, or null when nobody may read it any more.</summary>
    public Task<StoredContent?> FindAsync(Guid id, Guid jobId, CancellationToken cancellationToken) => QueryAsync(
        "SELECT name, content_type, size_bytes, sha256, slot FROM portaqor.temporary_file WHERE id = $1 AND job_id = $2 AND delete_after > now()",
        [PostgresFileStore.Id(id), PostgresFileStore.Id(jobId)],
        async reader => await reader.ReadAsync(cancellationToken)
            ? new StoredContent(id, reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetFieldValue<byte[]>(3), Slot(reader, 4))
            : null,
        cancellationToken);

    /// <summary>Opens the content, or returns null when it is gone. It is compared with the stored size and hash while it is read.</summary>
    /// <param name="file">From <see cref="FindAsync"/> or just stored.</param>
    /// <param name="lost">Makes the exception when the content turns out to be incomplete.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    public async Task<Stream?> OpenAsync(StoredContent file, Func<Exception> lost, CancellationToken cancellationToken)
    {
        // The built-in store checks expiry on every open. A replacement knows only the ID and may still have the bytes until the next sweep.
        if (file.Slot is null && (UsesSlots || !await QueryAsync(
            "SELECT 1 FROM portaqor.temporary_file WHERE id = $1 AND slot IS NULL AND completed_at IS NOT NULL AND delete_after > now()",
            [PostgresFileStore.Id(file.Id)], reader => reader.ReadAsync(cancellationToken), cancellationToken))) return null;

        var content = await (file.Slot is null ? store : slots).OpenReadAsync(file.Id, cancellationToken);
        return content is null ? null : new VerifiedStream(content, file.Size, file.Hash, lost);
    }

    /// <summary>
    /// Ends a file at once and deletes its content. It never throws: what does not work now is done by the sweep.
    /// </summary>
    public Task DeleteAsync(Guid id) => CleanAsync(id, $"UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE id = $1 RETURNING slot, {WhoseColumns}");

    /// <summary>The same for a file whose time is already over, for example because its job has just ended. Another file stays.</summary>
    public Task ReleaseAsync(Guid id) => CleanAsync(id, $"SELECT slot, {WhoseColumns} FROM portaqor.temporary_file WHERE id = $1 AND delete_after <= now()");

    /// <summary>Deletes what is over, and empties free slots to which content came too late.</summary>
    /// <returns>True when more is probably waiting.</returns>
    public async Task<bool> SweepAsync(CancellationToken cancellationToken)
    {
        var due = await QueryAsync(
            $"""
            (SELECT id, slot, {WhoseColumns} FROM portaqor.temporary_file WHERE delete_after <= now() ORDER BY delete_after LIMIT $1)
            UNION ALL
            SELECT NULL, slot, NULL, NULL, NULL FROM portaqor.temporary_file_slot
             WHERE file_id IS NULL
               AND pg_relation_size(('portaqor.temporary_file_piece_' || to_char(slot, 'FM000'))::regclass) > 0
            """,
            [new NpgsqlParameter<int> { TypedValue = SweepRows }],
            async reader =>
            {
                var rows = new List<(Guid? Id, short? Slot, Whose Whose)>();
                while (await reader.ReadAsync(cancellationToken)) rows.Add((reader.IsDBNull(0) ? null : reader.GetGuid(0), Slot(reader, 1), Whose.Read(reader, 2)));
                return rows;
            },
            cancellationToken);
        var removed = 0;
        foreach (var (id, slot, whose) in due)
        {
            // One file that cannot be deleted must not keep the others.
            if (await TryRemoveAsync(id, slot, whose, cancellationToken)) removed++;
        }

        // When nothing could be removed, asking again at once would not end.
        return due.Count >= SweepRows && removed > 0;
    }

    private async Task CleanAsync(Guid id, string findSlot)
    {
        // The call that made the file is often over or cancelled.
        using var limit = new CancellationTokenSource(CleaningTime);
        var whose = Whose.Unknown;
        try
        {
            var (isDue, slot) = await QueryAsync(
                findSlot, [PostgresFileStore.Id(id)],
                async reader =>
                {
                    if (!await reader.ReadAsync(limit.Token)) return default;
                    whose = Whose.Read(reader, 1);
                    return (true, Slot(reader, 0));
                },
                limit.Token);
            if (isDue) await TryRemoveAsync(id, slot, whose, limit.Token);
        }
        catch (Exception exception)
        {
            LogLater(logger, id, whose.Environment, whose.Site, whose.Originator, exception.GetType().Name);
        }
    }

    private async Task<bool> TryRemoveAsync(Guid? id, short? slot, Whose whose, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(CleaningTime);
        try
        {
            if (slot is { } used) return await slots.ReleaseAsync(used, id, limit.Token);
            // The host has replaced its store by the built-in one. Nobody can reach that content from here any more.
            if (UsesSlots) LogForeign(logger, id, whose.Environment, whose.Site, whose.Originator);
            else await store.DeleteAsync(id!.Value, limit.Token);
            // After the content and never before. Then a crash in between leaves a row that the sweep finds, and no content that nobody knows.
            await ChangeAsync(
                "DELETE FROM portaqor.temporary_file WHERE id = $1 AND slot IS NULL AND delete_after <= now() RETURNING id", [PostgresFileStore.Id(id)], limit.Token);
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogLater(logger, id, whose.Environment, whose.Site, whose.Originator, exception.GetType().Name);
            return false;
        }
    }

    /// <summary>True when a row was changed. The statement returns something for it.</summary>
    private Task<bool> ChangeAsync(string sql, NpgsqlParameter[] parameters, CancellationToken cancellationToken) =>
        QueryAsync(sql, parameters, reader => reader.ReadAsync(cancellationToken), cancellationToken);

    private Task<T> QueryAsync<T>(string sql, NpgsqlParameter[] parameters, Func<NpgsqlDataReader, Task<T>> read, CancellationToken cancellationToken) =>
        Repeatable.RunAsync(
            database.OpenAsync,
            async (connection, token) =>
            {
                // A parameter belongs to one command, and a second try has a second command.
                await using var command = new NpgsqlCommand(sql, connection);
                foreach (var parameter in parameters) command.Parameters.Add(parameter.Clone());
                await using var reader = await command.ExecuteReaderAsync(token);
                return await read(reader);
            },
            cancellationToken);

    /// <summary>For the log: whose a file is, as <see cref="OriginatorText"/> says it. A visitor's key is not stored with the file.</summary>
    private const string WhoseColumns = """
        environment, site, CASE WHEN contact_id IS NOT NULL THEN 'contact:' || contact_id WHEN owner_key = 'public' THEN 'visitor:none' ELSE owner_key END
        """;

    /// <summary>A dash where there is no file: an emptied slot, or a row that could not be read.</summary>
    private readonly record struct Whose(string Environment, string Site, string Originator)
    {
        public static Whose Unknown { get; } = new("-", "-", "-");

        public static Whose Read(DbDataReader reader, int first) =>
            reader.IsDBNull(first) ? Unknown : new(reader.GetString(first), reader.GetString(first + 1), reader.GetString(first + 2));
    }

    private static short? Slot(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt16(ordinal);

    private static NpgsqlParameter<string> Text(string value) => new() { TypedValue = value };

    private static NpgsqlParameter<long> Long(long value) => new() { TypedValue = value };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The temporary file {File} of {Environment}/{Site}, {Originator}, could not be deleted yet, and is deleted later: {Reason}")]
    private static partial void LogLater(ILogger logger, Guid? file, string environment, string site, string originator, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The temporary file {File} of {Environment}/{Site}, {Originator}, is in a store that is no longer registered. Its content has to be deleted there.")]
    private static partial void LogForeign(ILogger logger, Guid? file, string environment, string site, string originator);
}

/// <summary>A file that is about to be stored.</summary>
/// <param name="Id">Made by Portaqor.</param>
/// <param name="Name">From <see cref="FileNames.Clean"/>.</param>
/// <param name="ContentType">From <see cref="FileType"/>.</param>
internal sealed record NewFile(Guid Id, string Name, string ContentType);

/// <summary>A complete temporary file.</summary>
/// <param name="Id">Its row.</param>
/// <param name="Name">File name.</param>
/// <param name="ContentType">Content type.</param>
/// <param name="Size">In bytes.</param>
/// <param name="Hash">SHA-256.</param>
/// <param name="Slot">Null: the store of the host has the content.</param>
internal sealed record StoredContent(Guid Id, string Name, string ContentType, long Size, byte[] Hash, short? Slot);

/// <summary>Deletes temporary files whose time is over.</summary>
internal sealed class FileSweep(TemporaryFiles files) : IRetentionTask
{
    public static TimeSpan Pause => TimeSpan.FromSeconds(10);

    public string Name => "temporary files";

    public int Lock => 9;

    public TimeSpan Every => Pause;

    public Task<bool> RunBatchAsync(CancellationToken cancellationToken) => files.SweepAsync(cancellationToken);
}
