using System.Text.Json;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>
/// One snapshot per read, one short transaction per change. An open reserves a server-issued ID, so a delayed send, mark or end cannot act on a
/// replacement room. Selecting an audience always adds the caller's own reference before looking anything up.
/// </summary>
internal sealed class ConversationStore(NpgsqlConnection connection, SiteRuntime site, Guid contact, ConversationRequest request, ConversationDefinition definition, ConversationOptions options)
{
    private sealed record Entry(long Sequence, Guid From, JsonElement Data);

    // Joined stores the last sequence before this visit began. Only actual participants keep
    // a SinceJoin conversation alive. Following the scope alone must never expose earlier text.
    private sealed record History(List<Entry> Entries, Dictionary<Guid, long> Marks, Dictionary<Guid, long>? Joined = null)
    {
        public long Last => Entries.Count == 0 ? 0 : Entries[^1].Sequence;

        public long Start(Guid me) => Joined is null ? 0 : Joined.GetValueOrDefault(me, Last);
    }

    // Guid.Empty cannot be a viewer or arrive from the page. A different prefix separates
    // incompatible policies, so an older reader cannot address a restricted room, even by ID.
    private readonly Guid[] _prefix = options == ConversationOptions.Default ? [] :
        new Guid[(options.History == ConversationHistory.SinceJoin ? 1 : 2) + (options.TrackUnread ? 0 : 2)];

    private int PrivateLimit => options.Audience == ConversationAudience.EveryoneOnly ? 0 : options.MaxPrivateParticipants;

    private Guid[] Address(Guid[] audience) => _prefix.Length == 0 ? audience : [.. _prefix, .. audience];

    private const string Here = "(environment, site, scope, scope_key) = ($1, $2, $3, $4)";
    private const string Room = Here + " AND audience = $5";

    private const string Save = """
        INSERT INTO portaqor.conversation AS c (environment, site, scope, scope_key, audience, id, contact_id, participants, contacts, content, expires_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, clock_timestamp() + $11)
        ON CONFLICT (environment, site, scope, scope_key, audience) DO UPDATE
           SET content = excluded.content, participants = excluded.participants,
               contacts = ARRAY(SELECT DISTINCT unnest(c.contacts || excluded.contacts)),
               expires_at = CASE WHEN $12 THEN excluded.expires_at ELSE c.expires_at END
        RETURNING revision
        """;

    // One statement sees membership, history and private groups at the same instant. No row locks
    // or content transfer on an unchanged poll. Only a new participant needs a write transaction.
    private const string Read = $"""
        WITH active AS (
            SELECT DISTINCT ON (contact_id) viewer_id, contact_id FROM portaqor.live_presence
             WHERE {Here} AND expires_at > statement_timestamp()
             ORDER BY contact_id, since, viewer_id LIMIT 1001
        ), people AS MATERIALIZED (
            SELECT (SELECT viewer_id FROM active WHERE contact_id = $5) AS me,
                   ARRAY(SELECT viewer_id FROM active ORDER BY viewer_id) AS viewers
        ), target AS MATERIALIZED (
            SELECT me, viewers, CASE WHEN cardinality($6::uuid[]) = 0 THEN $6
                   ELSE ARRAY(SELECT DISTINCT unnest($6 || me) ORDER BY 1) END AS wanted
              FROM people
        )
        SELECT me, viewers, cardinality(wanted), id, revision, me = ANY(participants),
               CASE WHEN NOT (me = ANY(participants)) OR (revision = $7 AND me = $8) THEN NULL ELSE content END,
               (SELECT json_agg(audience) FROM (
                    SELECT participants AS audience FROM portaqor.conversation AS c
                     WHERE {Here} AND me = ANY(audience) AND expires_at > statement_timestamp()
                       AND cardinality(participants) <= $10 AND cardinality(audience) = cardinality(participants) + cardinality($9::uuid[])
                     ORDER BY c.audience LIMIT 100) groups)
          FROM target LEFT JOIN portaqor.conversation
            ON me IS NOT NULL AND cardinality(viewers) <= 1000 AND {Here}
           AND $11::boolean AND audience = ($9 || wanted) AND expires_at > statement_timestamp() AND participants && viewers
        """;

    public async Task<byte[]?> TryReadAsync(CancellationToken token)
    {
        await using var command = AtKey(Read, Parameters.Id(contact), Ids(request.Viewers ?? []), Parameters.Id(request.Revision), Parameters.Id(request.SeenAs),
            Ids(_prefix), Parameters.Number(PrivateLimit), new NpgsqlParameter<bool> { TypedValue = request.Viewers is not null || options.Audience != ConversationAudience.PrivateOnly });
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var viewers = reader.GetFieldValue<Guid[]>(1);
        var me = reader.IsDBNull(0) ? Guid.Empty : reader.GetGuid(0);
        CheckViewers(viewers.Length, me, reader.GetInt32(2));

        Guid? id = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        if (id is not null && !reader.GetBoolean(5)) return null; // Recheck under lock and record this participant.
        Guid? revision = reader.IsDBNull(4) ? null : reader.GetGuid(4);
        object rooms = reader.IsDBNull(7) ? Array.Empty<Guid[]>() : JsonElement.Parse(reader.GetString(7));
        if (id is not null && reader.IsDBNull(6))
            return JsonSerializer.SerializeToUtf8Bytes(new { id, me, viewers, @private = rooms, revision, unchanged = true }, PortaqorJson.Plain);

        var history = id is null ? new History([], []) : Load(reader.GetFieldValue<byte[]>(6));
        return Snapshot(id, me, viewers, rooms, revision, history);
    }

    private History Load(byte[] content)
    {
        var history = JsonSerializer.Deserialize<History>(content, PortaqorJson.Plain)!;
        if ((history.Joined is not null) != (options.History == ConversationHistory.SinceJoin))
            throw new PortaqorException(ErrorCode.Conflict, "The conversation has changed.");
        return history;
    }

    private void CheckViewers(int count, Guid me, int audience)
    {
        if (count > options.MaxViewers) throw new PortaqorException(ErrorCode.Limited, "Too many viewers for a conversation.");
        if (me == Guid.Empty) throw new PortaqorException(ErrorCode.Conflict, "Follow the scope before using a conversation.");
        if (audience == 1 || audience > PrivateLimit) throw PortaqorException.InvalidField("viewers", $"Choose 1 to {PrivateLimit - 1} other viewers.");
    }

    public async Task<byte[]> ApplyAsync(byte[]? data, CancellationToken token)
    {
        // Only opens need to agree about an absent row. Existing rooms use a row lock.
        if (request.Action == "open")
        {
            await using var take = AtKey("SELECT pg_advisory_xact_lock(hashtextextended('conversation/' || $1 || '/' || $2 || '/' || $3 || '/' || $4, 0))");
            await take.ExecuteNonQueryAsync(token);
        }

        var viewers = await ViewersAsync(token);
        var me = viewers.FirstOrDefault(pair => pair.Value == contact).Key;
        Guid[] audience = request.Viewers is null ? [] : [.. request.Viewers.Append(me).Distinct().Order()];
        CheckViewers(viewers.Count, me, audience.Length);
        var address = Address(audience);
        var (id, history, participants, revision, starter) = await FindAsync(address, viewers, token);
        if (request.Id is { } expected && expected != id) throw new PortaqorException(ErrorCode.Conflict, "The conversation has ended.");
        if (request.Action == "end" && options.End == ConversationEnd.Starter && starter != contact)
            throw new PortaqorException(ErrorCode.Denied, "Only the starter may end this conversation.");

        // The row lock orders a first read with simultaneous sends from this or another instance.
        if (id is not null && history.Joined is { } visits)
        {
            if (request.Action is "mark" or "end" && !visits.ContainsKey(me))
                throw new PortaqorException(ErrorCode.Conflict, "Join the conversation first.");
            visits.TryAdd(me, history.Last);
        }

        var opened = request.Action == "open" && id is null;
        var sent = false;
        var marked = false;
        if (opened)
        {
            if (audience.Any(person => !viewers.ContainsKey(person))) throw new PortaqorException(ErrorCode.Conflict, "A viewer has left.");
            if (audience.Length > 0) await CheckLimitAsync(token);
            id = Guid.NewGuid();
            if (options.History == ConversationHistory.SinceJoin)
            {
                var joined = new Dictionary<Guid, long> { [me] = 0 };
                foreach (var invited in audience) joined[invited] = 0;
                history = new History([], [], joined);
            }
        }
        else if (request.Action == "end")
        {
            await DeleteAsync(address, token);
            id = null;
            revision = null;
            history = new History([], []);
        }
        else if (request.Action == "send" && await RememberAsync(id!.Value, token))
        {
            history.Entries.Add(new Entry(history.Last + 1, me, JsonElement.Parse(data!)));
            if (history.Entries.Count > definition.Keep) history.Entries.RemoveRange(0, history.Entries.Count - definition.Keep);
            sent = true;
        }
        else if (request.Through is { } through)
        {
            var start = history.Start(me);
            if (through > history.Last - start) throw PortaqorException.InvalidField("through", "Cannot mark a future entry.");
            if (through + start > history.Marks.GetValueOrDefault(me))
            {
                history.Marks[me] = through + start;
                marked = true;
            }
        }

        // A later reader can join a conversation for everybody only while a previous participant still has a lease.
        if (id is { } current && (opened || marked || sent || (audience.Length == 0 && !participants.Contains(me))))
        {
            if (history.Joined is { } joined)
                foreach (var old in joined.Keys.Where(person => !viewers.ContainsKey(person))) joined.Remove(old);
            Guid[] members = audience.Length == 0 ? [.. history.Joined?.Keys ?? viewers.Keys.AsEnumerable()] : audience;
            Guid[] contacts = [.. members.Where(viewers.ContainsKey).Select(person => viewers[person])];
            foreach (var old in history.Marks.Keys.Where(person => !viewers.ContainsKey(person))) history.Marks.Remove(old);
            await using var save = AtKey(Save, Ids(address), Parameters.Id(current), Parameters.Id(contact), Ids(members), Ids(contacts),
                new NpgsqlParameter<byte[]> { TypedValue = JsonSerializer.SerializeToUtf8Bytes(history, PortaqorJson.Plain) },
                Parameters.Time(definition.Idle), new NpgsqlParameter<bool> { TypedValue = sent });
            revision = (Guid)(await save.ExecuteScalarAsync(token))!;
        }

        return Snapshot(id, me, viewers.Keys.Order(), await PrivateAsync(me, token), revision, history);
    }

    private byte[] Snapshot(Guid? id, Guid me, IEnumerable<Guid> viewers, object rooms, Guid? revision, History history)
    {
        var mark = history.Marks.GetValueOrDefault(me);
        // Only project after saving the shared history. No pre-join text, count or absolute sequence
        // leaves this process, including replies to a send, a retry, an open or a mark.
        var start = history.Start(me);
        var entries = start == 0 ? history.Entries :
            history.Entries.Where(entry => entry.Sequence > start).Select(entry => entry with { Sequence = entry.Sequence - start }).ToList();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            id,
            me,
            viewers,
            @private = rooms,
            revision,
            entries,
            unread = options.TrackUnread ? entries.Count(entry => entry.From != me && entry.Sequence > mark - start) : 0,
        }, PortaqorJson.Plain);
    }

    private async Task<Dictionary<Guid, Guid>> ViewersAsync(CancellationToken token)
    {
        var viewers = new Dictionary<Guid, Guid>();
        // An erasure deletes presence first. It waits for these calls before deleting their rooms. A rolling upgrade
        // can leave old leases with different references, so take the earliest visit once per contact.
        await using var command = AtKey($"""
            SELECT DISTINCT ON (contact_id) viewer_id, contact_id FROM (
                SELECT viewer_id, contact_id, since FROM portaqor.live_presence
                 WHERE {Here} AND expires_at > clock_timestamp() FOR KEY SHARE) p
             ORDER BY contact_id, since, viewer_id LIMIT 1001
            """);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) viewers[reader.GetGuid(0)] = reader.GetGuid(1);
        return viewers;
    }

    private async Task<(Guid? Id, History History, Guid[] Participants, Guid? Revision, Guid? Starter)> FindAsync(Guid[] audience, Dictionary<Guid, Guid> viewers, CancellationToken token)
    {
        await using var command = AtKey($"SELECT id, content, participants, expires_at > clock_timestamp(), revision, contact_id FROM portaqor.conversation WHERE {Room} FOR UPDATE", Ids(audience));
        await using var reader = await command.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token))
        {
            var participants = reader.GetFieldValue<Guid[]>(2);
            if (reader.GetBoolean(3) && participants.Any(viewers.ContainsKey))
                return (reader.GetGuid(0), Load(reader.GetFieldValue<byte[]>(1)), participants, reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5));
            await reader.CloseAsync();
            await DeleteAsync(audience, token);
        }

        return (null, new History([], []), [], null, null);
    }

    private async Task DeleteAsync(Guid[] audience, CancellationToken token)
    {
        await using var command = AtKey($"DELETE FROM portaqor.conversation WHERE {Room}", Ids(audience));
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<bool> RememberAsync(Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO portaqor.conversation_send (environment, site, id, contact_id, request)
            VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
            """, connection)
        {
            Parameters = { Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Id(id), Parameters.Id(contact), Parameters.Id(request.Request) },
        };
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    private async Task CheckLimitAsync(CancellationToken token)
    {
        await using var command = AtKey($"""
            SELECT count(*) FROM portaqor.conversation WHERE {Here} AND contact_id = $5
               AND audience[cardinality(audience)] <> $6 AND expires_at > now()
            """, Parameters.Id(contact), Parameters.Id(Guid.Empty));
        if ((long)(await command.ExecuteScalarAsync(token))! >= options.MaxPrivateConversations) throw new PortaqorException(ErrorCode.Limited, "End a conversation before starting another.");
    }

    private async Task<List<Guid[]>> PrivateAsync(Guid me, CancellationToken token)
    {
        var rooms = new List<Guid[]>();
        if (PrivateLimit == 0) return rooms;
        await using var command = AtKey($"""
            SELECT participants FROM portaqor.conversation WHERE {Here} AND $5 = ANY(audience) AND expires_at > clock_timestamp()
               AND cardinality(participants) <= $6 AND cardinality(audience) = cardinality(participants) + $7
             ORDER BY audience LIMIT 100
            """, Parameters.Id(me), Parameters.Number(PrivateLimit), Parameters.Number(_prefix.Length));
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rooms.Add(reader.GetFieldValue<Guid[]>(0));
        return rooms;
    }

    private NpgsqlCommand AtKey(string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection)
        {
            Parameters = { Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Text(request.Scope), Parameters.Text(request.Key) },
        };
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static NpgsqlParameter<Guid[]> Ids(Guid[] ids) => new() { TypedValue = ids };
}

/// <summary>Lease expiry also covers a process that disappeared without saying goodbye.</summary>
internal sealed class ConversationSweep(IDatabase database) : IRetentionTask
{
    private const string Statement = """
        DELETE FROM portaqor.conversation WHERE ctid = ANY (ARRAY(
            SELECT c.ctid FROM portaqor.conversation c
             WHERE c.expires_at <= now() OR NOT EXISTS (
                 SELECT 1 FROM portaqor.live_presence p
                  WHERE (p.environment, p.site, p.scope, p.scope_key) = (c.environment, c.site, c.scope, c.scope_key)
                    AND p.expires_at > now() AND p.viewer_id = ANY(c.participants))
             LIMIT 1000 FOR UPDATE SKIP LOCKED))
        """;

    public string Name => "conversations";

    public int Lock => 33;

    public TimeSpan Every => TimeSpan.FromSeconds(2);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Statement, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1000;
    }
}
