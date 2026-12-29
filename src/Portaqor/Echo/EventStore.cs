using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Echo;

/// <summary>One row of the table <c>event</c>.</summary>
internal sealed record StoredEvent(EventPosition Position, string Topic, string Kind, string? Subject, long? Revision, byte[]? Payload)
{
    /// <summary>For live delivery of messages to other contacts. Replay filters them in the query before counting rows.</summary>
    public Guid? ContactId { get; init; }

    /// <summary>A notice keeps its recipient filter in the subject. Its kind stays unknown to servers without support for notifications.</summary>
    public string? RecipientFilter => Kind switch
    {
        EventKinds.Notice => Subject,
        EventKinds.PrivateState => EventKinds.Audience,
        _ => Kind,
    };

    public AudienceMessage? Audience { get; } = (Kind == EventKinds.Notice ? Subject : Kind) is EventKinds.Audience or EventKinds.PrivateState && Payload is not null
        ? AudienceMessage.Read(Topic, Payload) : null;

    /// <summary>From the commit to the moment it was read, by the clock of the database.</summary>
    public TimeSpan Age { get; init; }

    /// <summary>A live delivery that can expire or be withdrawn while the frame waits in memory.</summary>
    public MessageCheck? Check { get; init; }
}

/// <summary>Share a pending check across simultaneous writes of a frame. A later write asks again.</summary>
internal sealed class MessageCheck(EventStore store, EventPosition position, Guid messageId)
{
    private readonly Lock _lock = new();
    private Task<bool>? _pending;

    public Guid Id => messageId;

    public Task<bool> IsCurrentAsync()
    {
        lock (_lock)
        {
            if (_pending is not { IsCompleted: false }) _pending = store.IsCurrentAsync(position, messageId, CancellationToken.None);
            return _pending;
        }
    }
}

/// <summary>Where an instance starts to read.</summary>
/// <param name="Epoch">Of the deployment, changed after a restore.</param>
/// <param name="Mark">Names the history of the positions.</param>
/// <param name="Position">Everything up to it has ended.</param>
internal sealed record EventStart(Guid Epoch, string Mark, EventPosition Position);

/// <summary>The next events.</summary>
/// <param name="Events">In their order.</param>
/// <param name="Waiting">Age of the oldest event that cannot be read yet, because an older transaction is still open.</param>
/// <param name="IsForeign">Rows come from another server, whose transaction numbers this one has not reached.</param>
/// <param name="Epoch">Differs from the start when another instance has begun a new history.</param>
internal sealed record EventPage(IReadOnlyList<StoredEvent> Events, TimeSpan? Waiting, bool IsForeign, Guid Epoch);

/// <summary>Reads the table <c>event</c>. Singleton, safe for concurrent use.</summary>
internal sealed class EventStore(IDatabase database) : IDisposable
{
    /// <summary>Rows of one question. A page that missed more reads its state again.</summary>
    public const int Most = 1000;

    /// <summary>Content of the events that one question hands out. A page that missed more reads its state again.</summary>
    public const int MostBytes = 1 << 20;

    private const int Seconds = 10;

    private const string Start = """
        SELECT pg_snapshot_xmin(pg_current_snapshot()) AS tx, 0::bigint AS seq, epoch,
               (SELECT system_identifier FROM pg_control_system()) AS cluster,
               substr(pg_walfile_name(pg_current_wal_insert_lsn()), 1, 8) AS timeline
          FROM portaqor.deployment
        """;

    // Both read one entry at an end of the primary key. min(created_at) or EXISTS would scan the table.
    private const string Status = """
        SELECT clock_timestamp() - (SELECT created_at FROM portaqor.event
                 WHERE tx >= (SELECT pg_snapshot_xmin(pg_current_snapshot())) ORDER BY tx, seq LIMIT 1) AS waiting,
               coalesce((SELECT tx FROM portaqor.event ORDER BY tx DESC, seq DESC LIMIT 1)
                        >= pg_snapshot_xmax(pg_current_snapshot()), false) AS foreign_rows,
               (SELECT epoch FROM portaqor.deployment)
        """;

    // Only rows below every running transaction: nothing can appear behind them later, in whatever order the transactions end.
    private const string Next = """
        SELECT tx, seq, topic, kind, subject, revision, CASE WHEN kind = 'private-state' THEN state_audience ELSE payload END, clock_timestamp() - created_at, contact_id, message_id
          FROM portaqor.event
         WHERE (tx, seq) > ($1, $2) AND tx < (SELECT pg_snapshot_xmin(pg_current_snapshot()))
           AND (expires_at IS NULL OR expires_at > statement_timestamp())
         ORDER BY tx, seq
         LIMIT $3
        """;

    // What is beyond the bound never leaves the database: the content is left out from there on, and the last column says so.
    private const string Missed = """
        SELECT tx, seq, topic, kind, subject, revision, CASE WHEN total <= $7 THEN payload END, age, contact_id, message_id, total <= $7
          FROM (
            SELECT e.tx, e.seq, e.topic, e.kind, e.subject, e.revision, CASE WHEN e.kind = 'private-state' THEN e.state_audience ELSE e.payload END AS payload, e.contact_id, e.message_id, clock_timestamp() - e.created_at AS age,
                   sum(coalesce(octet_length(e.payload::text), octet_length(e.state_audience::text), 0)) OVER (ORDER BY e.tx, e.seq) AS total
              FROM unnest($1::text[], $10::xid8[], $11::bigint[]) AS t (topic, tx, seq)
             CROSS JOIN LATERAL (
                SELECT x.* FROM portaqor.event x
                 CROSS JOIN LATERAL (VALUES (CASE WHEN x.kind = 'notice' THEN x.subject ELSE x.kind END)) AS route(kind)
                 WHERE x.topic = t.topic AND (x.tx, x.seq) > (coalesce(t.tx, $2), coalesce(t.seq, $3)) AND (x.tx, x.seq) <= ($4, $5)
                   AND (x.expires_at IS NULL OR x.expires_at > statement_timestamp())
                   AND ($12::boolean OR x.kind <> 'notice')
                   AND (route.kind <> 'others' OR x.contact_id <> $8)
                   AND (route.kind <> 'self' OR x.contact_id = $8)
                   AND (route.kind <> 'private-state' OR ($8 IS NOT NULL AND
                        ((x.state_audience->'contacts') ? $8::text OR (x.state_audience->'roles') ?| $9)))
                   AND (route.kind <> 'audience' OR ($8 IS NOT NULL AND
                        ((x.payload->'contacts') ? $8::text OR (x.payload->'roles') ?| $9)))
                 ORDER BY x.tx, x.seq LIMIT $6 + 1) e
             ORDER BY e.tx, e.seq
             LIMIT $6 + 1) missed
         ORDER BY tx, seq
        """;

    // After the rows, so that it cannot miss a removal between the two. A number above the next one of the server was invented.
    private const string IsComplete = """
        SELECT ($1, $2) >= (floor_tx, floor_seq) AND $1 <= pg_snapshot_xmax(pg_current_snapshot()) FROM portaqor.deployment
        """;

    private const string NewEpoch = """
        WITH d AS (
            UPDATE portaqor.deployment
               SET epoch = gen_random_uuid(), epoch_since = now(), floor_tx = '0', floor_seq = 0
             WHERE epoch = $1
         RETURNING 1
        )
        DELETE FROM portaqor.event WHERE EXISTS (SELECT 1 FROM d)
        """;

    // After a restart every page comes back within seconds. Their questions must not take all connections away from operations and jobs.
    private readonly SemaphoreSlim _places = new(8);

    public async Task<EventStart> FindStartAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Start, connection) { CommandTimeout = Seconds };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var epoch = reader.GetGuid(2);
        var mark = SHA256.HashData(Encoding.UTF8.GetBytes($"{epoch:D}/{reader.GetInt64(3)}/{reader.GetString(4)}"));
        return new EventStart(epoch, Convert.ToHexStringLower(mark.AsSpan(0, 4)), new EventPosition(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)));
    }

    /// <summary>
    /// The events after a position that no open transaction can still precede. The question about waiting events comes first: an event that
    /// becomes readable in between is then in the answer, and not forgotten until the next round.
    /// </summary>
    public async Task<EventPage> ReadAsync(EventPosition after, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = connection.CreateBatch();
        batch.Timeout = Seconds;
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Status));
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Next)
        {
            Parameters = { Parameters.Transaction(after.Transaction), Parameters.Number(after.Number), Parameters.Number(Most) },
        });
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        TimeSpan? waiting = await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetFieldValue<TimeSpan>(0);
        var (isForeign, epoch) = (reader.GetBoolean(1), reader.GetGuid(2));
        await reader.NextResultAsync(cancellationToken);
        return new EventPage(await ReadAsync(reader, cancellationToken), waiting, isForeign, epoch);
    }

    /// <summary>
    /// What a page missed between two positions on its topics. Null when that cannot be told completely: the first position is too old, was never
    /// given out, or more than <see cref="Most"/> events or <see cref="MostBytes"/> bytes of content follow it. Without a database it throws <see cref="ErrorCode.Unavailable"/>.
    /// </summary>
    public async Task<IReadOnlyList<StoredEvent>?> ReadMissedAsync(
        string[] topics, EventPosition[] starts, EventPosition after, EventPosition upTo, Guid? contactId, string[] roles, bool notices, CancellationToken cancellationToken)
    {
        await _places.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var batch = connection.CreateBatch();
            batch.Timeout = Seconds;
            batch.BatchCommands.Add(new NpgsqlBatchCommand(Missed)
            {
                Parameters =
                {
                    Parameters.Texts(topics), Parameters.Transaction(after.Transaction), Parameters.Number(after.Number),
                    Parameters.Transaction(upTo.Transaction), Parameters.Number(upTo.Number), Parameters.Number(Most), Parameters.Number(MostBytes), Parameters.Id(contactId),
                    Parameters.Texts(roles),
                    Parameters.Transactions(Array.ConvertAll(starts, position => position.Transaction)),
                    Parameters.Numbers(Array.ConvertAll(starts, position => position.Number)),
                    new NpgsqlParameter<bool> { TypedValue = notices && contactId.HasValue },
                },
            });
            batch.BatchCommands.Add(new NpgsqlBatchCommand(IsComplete)
            {
                Parameters = { Parameters.Transaction(after.Transaction), Parameters.Number(after.Number) },
            });
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            var events = new List<StoredEvent>();
            var fits = true;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetBoolean(10)) events.Add(Read(reader));
                else fits = false;
            }

            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return fits && reader.GetBoolean(0) && events.Count <= Most ? events : null;
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
        finally
        {
            _places.Release();
        }
    }

    /// <summary>After a restore. Nothing happens when another instance was faster, because the epoch is no longer the same then.</summary>
    public async Task BeginEpochAsync(Guid old, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(NewEpoch, connection) { CommandTimeout = Seconds, Parameters = { Parameters.Id(old) } };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The replay snapshot can predate a withdrawal or expiry, especially while a poll waits for a job list.
    /// Check all tracked deliveries in one round trip, preserving order and unrelated events.
    /// </summary>
    public async Task<IReadOnlyList<StoredEvent>?> ForDeliveryAsync(IReadOnlyList<StoredEvent>? events, CancellationToken cancellationToken)
    {
        if (events is null || !events.Any(item => item.Check is not null)) return events;
        var tracked = events.Where(item => item.Check is not null).ToArray();
        var current = await database.QueryAsync("""
            SELECT e.tx, e.seq
              FROM unnest($1::xid8[], $2::bigint[], $3::uuid[]) AS pending(tx, seq, id)
              JOIN portaqor.event e ON (e.tx, e.seq, e.message_id) = (pending.tx, pending.seq, pending.id)
             WHERE e.expires_at IS NULL OR e.expires_at > statement_timestamp()
            """,
            [
                Parameters.Transactions(Array.ConvertAll(tracked, item => item.Position.Transaction)),
                Parameters.Numbers(Array.ConvertAll(tracked, item => item.Position.Number)),
                new NpgsqlParameter<Guid[]> { TypedValue = Array.ConvertAll(tracked, item => item.Check!.Id) },
            ], reader => new EventPosition(reader.GetFieldValue<ulong>(0), reader.GetInt64(1)), cancellationToken);
        var visible = current.ToHashSet();
        return [.. events.Where(item => item.Check is null || visible.Contains(item.Position))];
    }

    /// <summary>A slow stream may still hold a live frame that was withdrawn on another instance.</summary>
    public async Task<bool> IsCurrentAsync(EventPosition position, Guid messageId, CancellationToken cancellationToken)
    {
        var found = await database.QueryAsync("""
            SELECT 1 FROM portaqor.event
             WHERE tx = $1 AND seq = $2 AND message_id = $3 AND (expires_at IS NULL OR expires_at > statement_timestamp())
            """, [Parameters.Transaction(position.Transaction), Parameters.Number(position.Number), Parameters.Id(messageId)], _ => true, cancellationToken);
        return found.Count != 0;
    }

    public void Dispose() => _places.Dispose();

    private async Task<List<StoredEvent>> ReadAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var events = new List<StoredEvent>();
        while (await reader.ReadAsync(cancellationToken)) events.Add(Read(reader));
        return events;
    }

    private StoredEvent Read(NpgsqlDataReader reader)
    {
        var position = new EventPosition(reader.GetFieldValue<ulong>(0), reader.GetInt64(1));
        return new StoredEvent(
            position,
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<byte[]>(6))
        {
            Age = reader.GetFieldValue<TimeSpan>(7),
            ContactId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
            Check = reader.IsDBNull(9) ? null : new MessageCheck(this, position, reader.GetGuid(9)),
        };
    }
}
