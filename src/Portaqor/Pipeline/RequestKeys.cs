using System.Buffers;
using System.Buffers.Text;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Pipeline;

/// <inheritdoc cref="IRequestKeys"/>
internal sealed partial class RequestKeys(IDatabase database, WorkUnits units, ILogger<RequestKeys> logger) : IRequestKeys
{
    /// <summary>A larger result is not kept.</summary>
    public const int MaxResult = 65_536;

    /// <summary>For the end of the call after its time limit: the answer of Dataverse on the way, the commit.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private static readonly SearchValues<char> Characters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    private const string Claim =
        """
        INSERT INTO portaqor.request_key (key_hash, environment, site, contact_id, operation, content_hash, owner, deadline_at, reference)
        VALUES ($1, $2, $3, $4, $5, $6, $7, now() + $8, $9)
        ON CONFLICT (key_hash) DO NOTHING
        """;

    private const string Load =
        """
        SELECT owner = $2 AS mine, content_hash,
               CASE WHEN state = 'started' AND deadline_at < clock_timestamp() THEN 'unknown' ELSE state END AS state,
               status, CASE WHEN least(result_until, created_at + $3::interval) <= statement_timestamp() THEN NULL
                            ELSE result::text END, job_id, record_deleted, file_hash
          FROM portaqor.request_key WHERE key_hash = $1
        """;

    /// <summary>
    /// The form of a key. A visitor has nothing else that tells him from others, so his must be 32 random bytes; one that a careless page sends
    /// for everybody would share the first result with all.
    /// </summary>
    public static bool IsKey(string? text, bool ofVisitor)
    {
        if (text is null || text.AsSpan().ContainsAnyExcept(Characters)) return false;
        if (!ofVisitor) return text.Length is >= 16 and <= 128;
        if (text.Length != 43) return false;
        Span<byte> bytes = stackalloc byte[32];
        // The method that answers with true or false throws for some texts.
        return Base64Url.DecodeFromChars(text, bytes, out _, out var written) is OperationStatus.Done && written == 32 && HasManyValues(bytes);
    }

    /// <summary>How a visitor's key is stored and compared.</summary>
    public static byte[] HashOfVisitor(string key) => SHA256.HashData(Encoding.ASCII.GetBytes(key));

    public RequestKey Read(PageCaller caller, byte[] content)
    {
        var hash = Hash(caller, caller.Call.Name, out var key);
        Span<byte> bytes = stackalloc byte[key.Length];
        Encoding.ASCII.GetBytes(key, bytes);
        try
        {
            return new RequestKey(hash, content, Guid.NewGuid(), HMACSHA256.HashData(bytes, hash))
            {
                ResultLifetime = (caller.Call.Definition as OperationDefinition)?.ResultLifetime,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static byte[] Hash(PageCaller caller, string operation, out string key)
    {
        var call = caller.Call;
        var header = caller.Http.Request.Headers[PageHeaders.RequestKey];
        if (header.Count != 1 || !IsKey(header[0], call.IsPublic))
            throw PortaqorException.InvalidField(PageHeaders.RequestKey, call.IsPublic ? "Send 32 random bytes as 43 Base64url characters." : "Send 16 to 128 letters, digits, '-' or '_'.");
        key = header[0]!;
        var who = call.Originator.ContactId is { } contact ? $"contact:{contact:D}" : "public";
        return KeyHash.Of(call.Site.Environment.Name, call.Site.Name, who, operation, key);
    }

    public async Task<Guid?> FindStartedJobAsync(PageCaller caller, string label, TimeSpan retention, CancellationToken cancellationToken)
    {
        var hash = Hash(caller, label, out _);
        if (caller.Call.IsPublic && caller.Http.Request.Headers[PageHeaders.JobKey] != caller.Http.Request.Headers[PageHeaders.RequestKey])
            throw PortaqorException.InvalidField(PageHeaders.JobKey, "Supply the original start key in both headers.");
        using var measured = caller.Call.Timings.Measure(CallPart.Database);
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT job_id FROM portaqor.request_key
                 WHERE key_hash = $1 AND state = 'done' AND status IN (200, 202) AND NOT record_deleted
                   AND created_at >= now() - $2
                """, connection)
            {
                Parameters = { Value(NpgsqlDbType.Bytea, hash), Value(NpgsqlDbType.Interval, retention) },
            };
            return await command.ExecuteScalarAsync(cancellationToken) is Guid id ? id : null;
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public async Task<StoredAnswer?> ClaimAsync(CallState call, RequestKey key, TimeSpan limit, Action<UnitOfWork>? with, CancellationToken cancellationToken)
    {
        while (true)
        {
            Row? row = null;
            var work = units.Begin();
            work.Add(
                WorkPhase.RequestKey,
                Claim,
                [
                    .. Place(call, key),
                    Value(NpgsqlDbType.Interval, limit + Margin),
                    Value(NpgsqlDbType.Text, call.Reference),
                ]);
            work.Add(WorkPhase.RequestKey, Load,
                [Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner), Value(NpgsqlDbType.Interval, key.ResultLifetime)],
                async (reader, token) => row = await ReadAsync(reader, key, token));
            with?.Invoke(work);
            // Sending it again is harmless, and the answer is needed.
            work.VerifyWith(static (_, _) => Task.FromResult(false));
            try
            {
                await call.CommitAsync(work, cancellationToken);
            }
            catch (CommitUnknownException exception)
            {
                // The work has not begun, so a repeated call must not wait for its end.
                await FailedAsync(call, key);
                cancellationToken.ThrowIfCancellationRequested();
                throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL did not confirm the claim of a request key.", exception);
            }

            // No row: the other call has released the key between the two statements.
            if (row is not { } found) continue;
            if (found.IsMine) return null;
            if (!found.HasSameContent) throw new PortaqorException(ErrorCode.KeyReused, "The request key was used with another content.");
            return found.State switch
            {
                "done" => found.Answer,
                "started" => throw new PortaqorException(ErrorCode.InProgress, "The first call with this request key is still running."),
                _ => throw new PortaqorException(ErrorCode.OutcomeUnknown, "The first call with this request key ended without a known result."),
            };
        }
    }

    public async Task<StoredAnswer?> FindAsync(CallState call, RequestKey key, CancellationToken cancellationToken)
    {
        using var measured = call.Timings.Measure(CallPart.Database);
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(Load, connection)
            {
                Parameters = { Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner), Value(NpgsqlDbType.Interval, key.ResultLifetime) },
            };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await ReadAsync(reader, key, cancellationToken) is { HasSameContent: true, State: "done" } found ? found.Answer : null;
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    public void Finish(UnitOfWork work, RequestKey key, StoredAnswer answer)
    {
        work.Add(
            WorkPhase.RequestKey,
            """
            SELECT portaqor.require((
                SELECT owner = $2 AND state <> 'done' FROM portaqor.request_key WHERE key_hash = $1 FOR NO KEY UPDATE), 'PQ003')
            """,
            [Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner)]);
        work.Add(
            WorkPhase.RequestKey,
            """
            UPDATE portaqor.request_key
               SET state = 'done', status = $3, job_id = $5, record_deleted = $6, file_hash = $7,
                   result = CASE WHEN created_at + $8::interval <= statement_timestamp() THEN NULL ELSE $4::jsonb END,
                   result_until = CASE WHEN $4::jsonb IS NOT NULL AND created_at + $8 > statement_timestamp() THEN created_at + $8 END
             WHERE key_hash = $1 AND owner = $2
            """,
            [
                Value(NpgsqlDbType.Bytea, key.Hash),
                Value(NpgsqlDbType.Uuid, key.Owner),
                Value(NpgsqlDbType.Smallint, (short)answer.Status),
                Value(NpgsqlDbType.Jsonb, answer.Result is { Length: <= MaxResult } result ? result : null),
                Value(NpgsqlDbType.Uuid, answer.JobId),
                Value(NpgsqlDbType.Boolean, answer.RecordDeleted),
                Value(NpgsqlDbType.Bytea, answer.FileHash is { } file ? key.Protect(file) : null),
                Value(NpgsqlDbType.Interval, key.ResultLifetime),
            ]);
        VerifyDone(work, key);
    }

    public void ClaimAndFinish(UnitOfWork work, CallState call, RequestKey key, StoredAnswer answer)
    {
        work.Add(
            WorkPhase.RequestKey,
            """
            INSERT INTO portaqor.request_key (key_hash, environment, site, contact_id, operation, content_hash, owner, state, deadline_at,
                reference, status, result, job_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, 'done', now(), $8, $9, $10, $11)
            ON CONFLICT (key_hash) DO NOTHING
            """,
            [
                .. Place(call, key),
                Value(NpgsqlDbType.Text, call.Reference),
                Value(NpgsqlDbType.Smallint, (short)answer.Status),
                Value(NpgsqlDbType.Jsonb, answer.Result is { Length: <= MaxResult } result ? result : null),
                Value(NpgsqlDbType.Uuid, answer.JobId),
            ]);
        work.Add(
            WorkPhase.RequestKey,
            "SELECT portaqor.require((SELECT owner = $2 FROM portaqor.request_key WHERE key_hash = $1), 'PQ003')",
            [Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner)]);
        VerifyDone(work, key);
    }

    public async Task FailedAsync(CallState call, RequestKey key)
    {
        try
        {
            // Not the token of the call: it has often ended already, and that is why the call failed.
            using var limit = new CancellationTokenSource(MaxWait);
            await using var connection = await database.OpenAsync(limit.Token);
            await using var command = new NpgsqlCommand(
                call.Effects.Possible
                    ? "UPDATE portaqor.request_key SET state = 'unknown' WHERE key_hash = $1 AND owner = $2 AND state = 'started'"
                    : "DELETE FROM portaqor.request_key WHERE key_hash = $1 AND owner = $2 AND state = 'started'",
                connection)
            {
                Parameters = { Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner) },
            };
            await command.ExecuteNonQueryAsync(limit.Token);
        }
        catch (Exception exception)
        {
            LogKept(logger, exception);
        }
    }

    private static void VerifyDone(UnitOfWork work, RequestKey key) => work.VerifyWith(async (connection, cancellationToken) =>
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.request_key WHERE key_hash = $1 AND owner = $2 AND state = 'done')", connection)
        {
            Parameters = { Value(NpgsqlDbType.Bytea, key.Hash), Value(NpgsqlDbType.Uuid, key.Owner) },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    });

    private static NpgsqlParameter[] Place(CallState call, RequestKey key) =>
    [
        Value(NpgsqlDbType.Bytea, key.Hash),
        Value(NpgsqlDbType.Text, call.Site.Environment.Name),
        Value(NpgsqlDbType.Text, call.Site.Name),
        Value(NpgsqlDbType.Uuid, call.Originator.ContactId),
        Value(NpgsqlDbType.Text, call.Name),
        Value(NpgsqlDbType.Bytea, key.Protect(key.Content)),
        Value(NpgsqlDbType.Uuid, key.Owner),
    ];

    private static NpgsqlParameter Value(NpgsqlDbType type, object? value) => new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    private static async Task<Row?> ReadAsync(DbDataReader reader, RequestKey key, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var mine = reader.GetBoolean(0);
        var same = mine || key.Matches(reader.GetFieldValue<byte[]>(1), key.Content);
        var state = reader.GetString(2);
        return new Row(mine, same, state, state != "done" ? null : new StoredAnswer(
            reader.GetInt16(3),
            reader.IsDBNull(4) ? null : Encoding.UTF8.GetBytes(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetGuid(5),
            reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7)));
    }

    private static bool HasManyValues(ReadOnlySpan<byte> bytes)
    {
        Span<bool> seen = stackalloc bool[256];
        seen.Clear();
        var different = 0;
        foreach (var value in bytes)
        {
            if (!seen[value]) different++;
            seen[value] = true;
        }

        return different >= 16;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A request key could not be released. Until its time limit a repeated call gets in_progress, then outcome_unknown.")]
    private static partial void LogKept(ILogger logger, Exception exception);

    private readonly record struct Row(bool IsMine, bool HasSameContent, string State, StoredAnswer? Answer);
}
