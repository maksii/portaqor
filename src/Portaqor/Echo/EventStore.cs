using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Portaqor.Definitions;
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

    /// <summary>Present only where the current host limits live progress for some job types.</summary>
    public Registrations? ProgressPolicy { get; init; }

    /// <summary>A broadcast from an older writer can still be on the public topic after a policy change.</summary>
    public bool ContactsOnly { get; init; }
}

/// <summary>All recipients of one live frame share this key. A position alone can repeat after a restore.</summary>
internal sealed class MessageCheck(EventStore store, EventPosition position, Guid id)
{
    public EventStore Store => store;

    public EventPosition Position => position;

    public Guid Id => id;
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
internal sealed class EventStore(IDatabase database, Registrations registrations) : IDisposable
{
    /// <summary>Rows of one question. A page that missed more reads its state again.</summary>
    public const int Most = 1000;

    /// <summary>Content of the events that one question hands out. A page that missed more reads its state again.</summary>
    public const int MostBytes = 1 << 20;

    private const int Seconds = 10;

    // Apply tighter policies to older retained rows as well. A signed-in-only broadcast uses the contact audience topic on new writes.
    private readonly string[] _namedOnly = [.. registrations.Messages.Values.Where(m => m.NamedRecipientsOnly).Select(m => m.Name)];
    private readonly string[] _noReplay = [.. registrations.Messages.Values.Where(m => !m.Replay).Select(m => m.Name)];
    private readonly string[] _signedIn = [.. registrations.Messages.Values.Where(m => m.IsBroadcast && !m.IncludeVisitors).Select(m => m.Name)];
    private readonly Registrations? _progressPolicy = registrations.Jobs.Values.Any(j => j.LiveProgressBytes < 1024) ? registrations : null;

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

    // Reject earlier whole-scope, site-wide or role sends if a registration now requires individual recipients.
    private const string Broad = """
        (x.kind IN ('others', 'live-others')
         OR (x.kind IN ('message', 'live-message') AND split_part(x.topic, '/', 3) <> 'contact')
         OR (x.kind IN ('audience', 'live-audience') AND x.payload->'roles' IS DISTINCT FROM '[]'::jsonb))
        """;

    // Only rows below every running transaction: nothing can appear behind them later, in whatever order the transactions end.
    private const string Next = $"""
        SELECT tx, seq, topic, kind, subject, revision, CASE WHEN kind = 'private-state' THEN state_audience ELSE payload END, clock_timestamp() - created_at, contact_id, message_id
          FROM portaqor.event x
         WHERE (tx, seq) > ($1, $2) AND tx < (SELECT pg_snapshot_xmin(pg_current_snapshot()))
           AND (expires_at IS NULL OR expires_at > statement_timestamp())
           AND (x.subject <> ALL ($4::text[]) OR NOT {Broad})
         ORDER BY tx, seq
         LIMIT $3
        """;

    // What is beyond the bound never leaves the database: the content is left out from there on, and the last column says so.
    private const string Missed = $"""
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
                   AND (x.subject <> ALL ($15::text[]) OR NOT {Broad})
                   AND x.kind NOT IN ('live-message', 'live-others', 'live-self', 'live-audience')
                   AND (x.kind NOT IN ('message', 'others', 'self', 'audience') OR x.subject <> ALL ($13::text[]))
                   AND ($8::uuid IS NOT NULL OR x.kind <> 'message' OR x.subject <> ALL ($14::text[]))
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

    // One query at a time for live checks. While it runs, other tabs join the next query, up to a page of distinct messages.
    private readonly SemaphoreSlim _writer = new(1);
    private readonly Lock _messages = new();
    private LiveBatch? _next;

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
            Parameters = { Parameters.Transaction(after.Transaction), Parameters.Number(after.Number), Parameters.Number(Most), Parameters.Texts(_namedOnly) },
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
                    Parameters.Texts(_noReplay), Parameters.Texts(_signedIn), Parameters.Texts(_namedOnly),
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
        if (events is null) return null;
        List<MessageCheck>? tracked = null;
        foreach (var item in events)
            if (item.Check is { } check) (tracked ??= []).Add(check);
        if (tracked is null) return events;
        await _places.WaitAsync(cancellationToken);
        try
        {
            var missing = await MissingAsync(tracked, cancellationToken);
            if (missing is null) return events;
            return [.. events.Where(item => item.Check is null || !missing.Contains(item.Check))];
        }
        finally
        {
            _places.Release();
        }
    }

    /// <summary>Queue exactly what a stream can write without waiting again. No caller joins a check once its query has started.</summary>
    public Task<HashSet<MessageCheck>?> CheckLiveAsync(List<Frame> frames)
    {
        lock (_messages)
        {
            if (_next is null || _next.Checks.Count + frames.Count > Most) _next = new LiveBatch();
            foreach (var frame in frames)
                if (frame.Check is { } check) _next.Checks.Add(check);
            return _next.Result ??= CheckAsync(_next);
        }
    }

    public void Dispose()
    {
        _places.Dispose();
        _writer.Dispose();
    }

    private async Task<HashSet<MessageCheck>?> CheckAsync(LiveBatch batch)
    {
        // Leave the lock before opening a connection. A disconnected page stops waiting without cancelling the other pages' query.
        await Task.Yield();
        await _writer.WaitAsync(CancellationToken.None);
        try
        {
            lock (_messages)
            {
                if (_next == batch) _next = null;
            }

            return await MissingAsync([.. batch.Checks], CancellationToken.None);
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task<HashSet<MessageCheck>?> MissingAsync(List<MessageCheck> checks, CancellationToken cancellationToken)
    {
        var transactions = new ulong[checks.Count];
        var numbers = new long[checks.Count];
        var ids = new Guid[checks.Count];
        for (var i = 0; i < checks.Count; i++)
        {
            var check = checks[i];
            transactions[i] = check.Position.Transaction;
            numbers[i] = check.Position.Number;
            ids[i] = check.Id;
        }

        // Ordinals identify the input, including a stale key at the same position. Usually nothing comes back.
        var missing = await database.QueryAsync("""
            SELECT pending.n::int - 1
              FROM unnest($1::xid8[], $2::bigint[], $3::uuid[]) WITH ORDINALITY AS pending(tx, seq, id, n)
             WHERE NOT EXISTS (
                 SELECT FROM portaqor.event e
                  WHERE (e.tx, e.seq, e.message_id) = (pending.tx, pending.seq, pending.id)
                    AND (e.expires_at IS NULL OR e.expires_at > statement_timestamp()))
            """,
            [Parameters.Transactions(transactions), Parameters.Numbers(numbers), new NpgsqlParameter<Guid[]> { TypedValue = ids }],
            reader => reader.GetInt32(0), cancellationToken);
        return missing.Count == 0 ? null : [.. missing.Select(index => checks[index])];
    }

    private sealed class LiveBatch
    {
        public HashSet<MessageCheck> Checks { get; } = [];

        public Task<HashSet<MessageCheck>?>? Result { get; set; }
    }

    private async Task<List<StoredEvent>> ReadAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var events = new List<StoredEvent>();
        while (await reader.ReadAsync(cancellationToken)) events.Add(Read(reader));
        return events;
    }

    private StoredEvent Read(NpgsqlDataReader reader)
    {
        var position = new EventPosition(reader.GetFieldValue<ulong>(0), reader.GetInt64(1));
        var topic = reader.GetString(2);
        var storedKind = reader.GetString(3);
        var kind = storedKind switch
        {
            "live-message" => EventKinds.Message,
            "live-others" => EventKinds.Others,
            "live-self" => EventKinds.Self,
            "live-audience" => EventKinds.Audience,
            _ => storedKind,
        };
        var subject = reader.IsDBNull(4) ? null : reader.GetString(4);
        return new StoredEvent(
            position,
            topic,
            kind,
            subject,
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<byte[]>(6))
        {
            ContactsOnly = kind == EventKinds.Message && _signedIn.Length > 0 && Array.IndexOf(_signedIn, subject) >= 0,
            ProgressPolicy = kind == EventKinds.Job ? _progressPolicy : null,
            Age = reader.GetFieldValue<TimeSpan>(7),
            ContactId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
            Check = reader.IsDBNull(9) ? null : new MessageCheck(this, position, reader.GetGuid(9)),
        };
    }
}
