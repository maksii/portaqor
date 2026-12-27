using System.Buffers;
using System.Data;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <summary>
/// The built-in store. The content of one file fills one of 256 small tables, its slot, which is emptied with TRUNCATE: DELETE would leave the
/// bytes on the disk. <see cref="TemporaryFiles"/> reserves the slot before anything is saved.
/// </summary>
/// <remarks>
/// Content travels only through binary COPY, because parameters and SQL text can end in the log of the server. Each piece is a transaction
/// of its own, so a slow upload never holds one open.
/// </remarks>
internal sealed class PostgresFileStore(IDatabase database) : ITemporaryFileStore
{
    public const int PieceSize = 512 * 1024;

    /// <summary>An empty file has one empty piece, so that it differs from one whose content was lost.</summary>
    public static int CountPieces(long size) => (int)Math.Max((size + PieceSize - 1) / PieceSize, 1);

    /// <summary>
    /// Table of a slot. Every statement names it: through the parent, a prepared statement would lock all 256, and no slot could be emptied.
    /// </summary>
    public static string Table(short slot) =>
        slot is >= 0 and < 256
            ? $"portaqor.temporary_file_piece_{slot.ToString("000", CultureInfo.InvariantCulture)}"
            : throw new ArgumentOutOfRangeException(nameof(slot));

    public async Task SaveAsync(Guid id, Stream content, CancellationToken cancellationToken)
    {
        var slot = await RunAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand("SELECT slot FROM portaqor.temporary_file WHERE id = $1", connection) { Parameters = { Id(id) } };
                return await command.ExecuteScalarAsync(token) as short?;
            },
            cancellationToken) ?? throw new InvalidOperationException($"No slot is reserved for the file {id}.");
        var buffer = ArrayPool<byte>.Shared.Rent(PieceSize);
        try
        {
            for (var number = 0; ; number++)
            {
                var length = await content.ReadAtLeastAsync(buffer.AsMemory(0, PieceSize), PieceSize, throwOnEndOfStream: false, cancellationToken);
                if (length > 0 || number == 0) await SavePieceAsync(slot, id, number, buffer.AsMemory(0, length), cancellationToken);
                if (length < PieceSize) return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Stream?> OpenReadAsync(Guid id, CancellationToken cancellationToken)
    {
        var place = await RunAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    "SELECT slot, pieces FROM portaqor.temporary_file WHERE id = $1 AND slot IS NOT NULL AND completed_at IS NOT NULL AND delete_after > now()",
                    connection)
                {
                    Parameters = { Id(id) },
                };
                await using var reader = await command.ExecuteReaderAsync(token);
                return await reader.ReadAsync(token) ? (Slot: reader.GetInt16(0), Pieces: reader.GetInt32(1)) : default((short Slot, int Pieces)?);
            },
            cancellationToken);
        if (place is not var (slot, pieces)) return null;
        // After a crash of PostgreSQL the row is still there, and the pieces are gone.
        var isPresent = await RunAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand($"SELECT count(*) = $2 FROM {Table(slot)} WHERE file_id = $1", connection)
                {
                    Parameters = { Id(id), new NpgsqlParameter<int> { TypedValue = pieces } },
                };
                return (bool)(await command.ExecuteScalarAsync(token))!;
            },
            cancellationToken);
        return isPresent ? new PieceStream(this, slot, id, pieces) : null;
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var slot = await RunAsync(
            async (connection, token) =>
            {
                await using var command = new NpgsqlCommand(
                    "UPDATE portaqor.temporary_file SET delete_after = '-infinity' WHERE id = $1 RETURNING slot", connection) { Parameters = { Id(id) } };
                return await command.ExecuteScalarAsync(token) as short?;
            },
            cancellationToken);
        if (slot is { } used) await ReleaseAsync(used, id, cancellationToken);
    }

    /// <summary>
    /// Whether the pieces are complete, together with a change of the row. It can be sent again after a lost answer.
    /// </summary>
    /// <returns>False when pieces are missing, for example after a crash of PostgreSQL, or when the time is over.</returns>
    public Task<bool> CompleteAsync(short slot, Guid id, long size, byte[] hash, CancellationToken cancellationToken) => RunAsync(
        async (connection, token) =>
        {
            await using var command = new NpgsqlCommand(
                $"""
                UPDATE portaqor.temporary_file f
                   SET size_bytes = $2, reserved_bytes = greatest($2, 1), pieces = $3, sha256 = $4, completed_at = now()
                 WHERE f.id = $1 AND (f.completed_at IS NULL OR f.sha256 = $4) AND f.delete_after > now()
                   AND (SELECT (count(*), coalesce(sum(octet_length(p.bytes)), 0)) = ($3, $2) FROM {Table(slot)} p WHERE p.file_id = $1)
                RETURNING f.id
                """,
                connection)
            {
                Parameters =
                {
                    Id(id),
                    new NpgsqlParameter<long> { TypedValue = size },
                    new NpgsqlParameter<int> { TypedValue = CountPieces(size) },
                    new NpgsqlParameter<byte[]> { TypedValue = hash },
                },
            };
            return await command.ExecuteScalarAsync(token) is not null;
        },
        cancellationToken);

    /// <summary>Empties a slot, removes the row of the file and frees the slot, all or nothing.</summary>
    /// <remarks>
    /// Not through <see cref="UnitOfWork"/>, which repeats when a lock is not free: whoever reads this slot at the moment, such as
    /// <c>pg_dump</c>, does so for longer than a repetition waits. The sweep comes again.
    /// </remarks>
    /// <param name="slot">The slot.</param>
    /// <param name="id">Its file, whose time must be over. Null: the slot is free and has content that arrived too late.</param>
    /// <param name="cancellationToken">Ends waiting.</param>
    /// <returns>False when somebody else did it, the file may still be read or the slot is in use.</returns>
    public Task<bool> ReleaseAsync(short slot, Guid? id, CancellationToken cancellationToken) => RunAsync(
        async (connection, token) =>
        {
            await using var batch = new NpgsqlBatch(connection)
            {
                BatchCommands =
                {
                    new("SELECT set_config('lock_timeout', '500ms', true)"),
                    // Waits for an upload that is being completed at this moment.
                    new("SELECT 1 FROM portaqor.temporary_file WHERE id = $1 FOR UPDATE") { Parameters = { Id(id) } },
                    new(
                        """
                        SELECT portaqor.require((
                            SELECT true FROM portaqor.temporary_file_slot s
                             WHERE s.slot = $1 AND s.file_id IS NOT DISTINCT FROM $2::uuid
                               AND NOT EXISTS (SELECT 1 FROM portaqor.temporary_file f WHERE f.id = $2 AND f.delete_after > now())
                               FOR UPDATE OF s), 'PQ004')
                        """)
                    {
                        Parameters = { Number(slot), Id(id) },
                    },
                    new($"TRUNCATE {Table(slot)}"),
                    new("UPDATE portaqor.temporary_file_slot SET file_id = NULL WHERE slot = $1") { Parameters = { Number(slot) } },
                    new("DELETE FROM portaqor.temporary_file WHERE id = $1") { Parameters = { Id(id) } },
                },
            };
            try
            {
                await batch.ExecuteNonQueryAsync(token);
                return true;
            }
            catch (PostgresException exception) when (exception.SqlState is DatabaseErrors.WrongState or PostgresErrorCodes.LockNotAvailable)
            {
                return false;
            }
        },
        cancellationToken);

    internal static NpgsqlParameter Id(Guid? id) => new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)id ?? DBNull.Value };

    private static NpgsqlParameter<short> Number(short slot) => new() { TypedValue = slot };

    /// <returns>The number of stored rows.</returns>
    private Task<ulong> SavePieceAsync(short slot, Guid id, int number, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var tries = 0;
        return RunAsync(
            async (connection, token) =>
            {
                tries++;
                try
                {
                    await using var import = await connection.BeginBinaryImportAsync($"COPY {Table(slot)} (slot, file_id, number, bytes) FROM STDIN (FORMAT binary)", token);
                    await import.StartRowAsync(token);
                    await import.WriteAsync(slot, NpgsqlDbType.Smallint, token);
                    await import.WriteAsync(id, NpgsqlDbType.Uuid, token);
                    await import.WriteAsync(number, NpgsqlDbType.Integer, token);
                    await import.WriteAsync(bytes, NpgsqlDbType.Bytea, token);
                    return await import.CompleteAsync(token);
                }
                catch (PostgresException exception) when (tries > 1 && exception.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    // The first time had worked, and only its answer was lost.
                    return 1ul;
                }
            },
            cancellationToken);
    }

    /// <summary>The text of these statements differs by slot, so they stay out of the cache of prepared ones.</summary>
    private Task<T> RunAsync<T>(Func<NpgsqlConnection, CancellationToken, Task<T>> run, CancellationToken cancellationToken) =>
        Repeatable.RunAsync(database.Unprepared.OpenConnectionAsync, run, cancellationToken);

    /// <summary>
    /// Reads one piece after the other. Between two pieces it holds no connection, because nobody knows how slow the reader is. A piece that is
    /// missing ends the stream; <see cref="VerifiedStream"/> notices that.
    /// </summary>
    private sealed class PieceStream(PostgresFileStore store, short slot, Guid id, int pieces) : ForwardStream
    {
        // Not from a pool: whoever disposes the stream during a read would give away an array that is still written to.
        private byte[] _buffer = [];
        private int _next;
        private int _position;
        private int _length;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            if (_position == _length && _next < pieces)
            {
                (_position, _length) = (0, 0);
                _length = await store.RunAsync(ReadPieceAsync, cancellationToken);
                _next = _length == 0 ? pieces : _next + 1;
            }

            var count = Math.Min(buffer.Length, _length - _position);
            _buffer.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        private async Task<int> ReadPieceAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand($"SELECT octet_length(bytes), bytes FROM {Table(slot)} WHERE file_id = $1 AND number = $2", connection)
            {
                Parameters = { Id(id), new NpgsqlParameter<int> { TypedValue = _next } },
            };
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return 0;
            // A longer piece must not pass verification just because its first 512 KB still match.
            var length = Math.Min(reader.GetInt32(0), PieceSize + 1);
            if (_buffer.Length < length) _buffer = GC.AllocateUninitializedArray<byte>(length);
            await using var bytes = await reader.GetStreamAsync(1, cancellationToken);
            return await bytes.ReadAtLeastAsync(_buffer.AsMemory(0, length), length, throwOnEndOfStream: false, cancellationToken);
        }
    }
}
