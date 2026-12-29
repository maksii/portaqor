using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>
/// One snapshot per read, one short transaction per change. An open reserves a server-issued ID, so a delayed send, mark or end cannot act on a
/// replacement room. Selecting an audience always adds the caller's own reference before looking anything up.
/// </summary>
internal sealed partial class ConversationStore(NpgsqlConnection connection, SiteRuntime site, Guid contact, ConversationRequest request, ConversationDefinition definition, ConversationOptions options)
{
    private sealed record Entry(long Sequence, Guid From, JsonElement Data, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? At);

    // Joined stores the last sequence before this visit began. Only actual participants keep
    // a SinceJoin conversation alive. Following the scope alone must never expose earlier text.
    private sealed record History(Dictionary<Guid, long> Marks, Dictionary<Guid, long>? Joined = null, long Last = 0)
    {
        public bool Mark(Guid me, long through)
        {
            var start = Start(me);
            if (through > Last - start) throw PortaqorException.InvalidField("through", "Cannot mark a future entry.");
            if (through + start <= Marks.GetValueOrDefault(me)) return false;
            Marks[me] = through + start;
            return true;
        }

        public long Start(Guid me) => Joined is null ? 0 : Joined.GetValueOrDefault(me, Last);
    }

    // Guid.Empty cannot be a viewer or arrive from the page. A different prefix separates
    // incompatible policies, so an older reader cannot address a restricted room, even by ID.
    private readonly Guid[] _prefix = Prefix(definition, options);

    private static Guid[] Prefix(ConversationDefinition definition, ConversationOptions options)
    {
        // Encode the settings that affect retained data in one fixed-size part of the database key.
        // Leave the UUID version zero so this can never equal a randomly generated viewer reference.
        Span<byte> stamp = stackalloc byte[16];
        stamp.Clear();
        stamp[0] = (byte)options.History;
        stamp[1] = (byte)options.Invitation;
        stamp[2] = options.TrackUnread ? (byte)1 : (byte)0;
        stamp[3] = (byte)(options.KeepAtMost ?? definition.Keep);
        BinaryPrimitives.WriteUInt16LittleEndian(stamp[4..], (ushort)options.MinParticipants);
        stamp[6] = 1; // Per-entry storage format, isolated from hosts that overwrite a whole history.
        stamp[7] = options.ShowTime ? (byte)1 : (byte)0;
        // These settings determine which visits the server records at open and on later writes.
        // Keep the high nibble clear for the UUID version.
        if (options.ResolveParticipants) stamp[7] |= 2;
        if (options.ResolveAuthors) stamp[7] |= 4;
        if (options.OnChange is not null) stamp[7] |= 8;
        BinaryPrimitives.WriteInt64LittleEndian(stamp[8..], (options.IdleAtMost ?? definition.Idle).Ticks);
        return [Guid.Empty, new Guid(stamp)];
    }

    private int PrivateLimit => options.Audience == ConversationAudience.EveryoneOnly ? 0 : options.MaxPrivateParticipants;

    private Guid[] Address(Guid[] audience) => [.. _prefix, .. audience];

    private const string Here = "(environment, site, scope, scope_key) = ($1, $2, $3, $4)";
    private const string Room = Here + " AND audience = $5";

    private const string Save = """
        INSERT INTO portaqor.conversation AS c (environment, site, scope, scope_key, audience, id, contact_id, participants, contacts, content, expires_at, min_participants)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, clock_timestamp() + $11, $13)
        ON CONFLICT (environment, site, scope, scope_key, audience) DO UPDATE
           SET content = excluded.content, participants = excluded.participants, min_participants = excluded.min_participants,
               contacts = ARRAY(SELECT DISTINCT unnest(c.contacts || excluded.contacts)),
               expires_at = CASE WHEN $12 THEN excluded.expires_at ELSE c.expires_at END
        """;

    // Keep mappings for the same visits that determine membership. Use the already-authorized
    // snapshot so a concurrent lease expiry cannot attribute an entry to a later visit.
    private const string SaveWithParticipants = "WITH saved AS (" + Save + """
         RETURNING environment, site, id)
        INSERT INTO portaqor.conversation_participant (environment, site, id, viewer_id, contact_id)
        SELECT environment, site, id, viewer, person FROM saved
         CROSS JOIN unnest($14::uuid[], $15::uuid[]) AS v(viewer, person)
        ON CONFLICT DO NOTHING
        """;

    // One statement sees membership, history and private groups at the same instant. No row locks
    // or content transfer on an unchanged poll. Only a new participant needs a write transaction.
    // The mine CTE finds invitations by the unique reference for this visit. Filtering the key
    // afterwards avoids scanning every group on a popular key. The entry scan runs only on a change.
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
        ), room AS MATERIALIZED (
            SELECT me, viewers, cardinality(wanted) AS size, id, revision, me = ANY(participants) AS joined,
                   CASE WHEN NOT (me = ANY(participants)) OR (revision = $7 AND me = $8) THEN NULL ELSE content END AS content
              FROM target LEFT JOIN portaqor.conversation
                ON me IS NOT NULL AND cardinality(viewers) <= 1000 AND {Here}
               AND $11::boolean AND audience = ($9::uuid[] || wanted) AND expires_at > statement_timestamp()
               AND portaqor.conversation_active(participants, viewers, min_participants)
        )
        SELECT room.*,
               (WITH mine AS MATERIALIZED (
                    SELECT scope_key, audience, participants, min_participants FROM portaqor.conversation
                     WHERE $10::integer > 0 AND environment = $1 AND site = $2 AND scope = $3
                       AND audience @> ARRAY[me] AND expires_at > statement_timestamp())
                SELECT json_agg(audience) FROM (
                    SELECT c.audience[3:] AS audience FROM mine AS c
                     WHERE c.scope_key = $4 AND c.audience[1:2] = $9 AND cardinality(c.audience) <= 2 + $10
                       AND portaqor.conversation_active(c.participants, viewers, c.min_participants)
                     ORDER BY c.audience LIMIT 100) groups),
               messages.*
          FROM room LEFT JOIN LATERAL (
              SELECT array_agg(sequence), array_agg(viewer_id), array_agg(at), array_agg(data)
              FROM (SELECT sequence, viewer_id, at, data FROM portaqor.conversation_entry e
                     WHERE room.content IS NOT NULL AND e.environment = $1 AND e.site = $2 AND e.id = room.id
                     ORDER BY e.sequence) retained
          ) messages ON true
        """;

    public async Task<byte[]?> TryReadAsync(CancellationToken token, Guid? expected = null)
    {
        await using var command = AtKey(Read, Parameters.Id(contact), Ids(request.Viewers ?? []), Parameters.Id(request.Revision), Parameters.Id(request.SeenAs),
            Ids(_prefix), Parameters.Number(PrivateLimit), new NpgsqlParameter<bool> { TypedValue = request.Viewers is not null || options.Audience != ConversationAudience.PrivateOnly });
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var viewers = reader.GetFieldValue<Guid[]>(1);
        var me = reader.IsDBNull(0) ? Guid.Empty : reader.GetGuid(0);
        CheckViewers(viewers.Length, me, reader.GetInt32(2));

        Guid? id = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        if (expected is not null && expected != id) throw new PortaqorException(ErrorCode.Conflict, "The conversation has ended.");
        // A send may have waited for a concurrent writer until a recipient's lease expired.
        if (request.Action == "send" && request.Viewers is not null) CheckRecipients(me, viewers.Contains);
        if (id is not null && !reader.GetBoolean(5)) return null; // Recheck under lock and record this participant.
        Guid? revision = reader.IsDBNull(4) ? null : reader.GetGuid(4);
        object rooms = reader.IsDBNull(7) ? Array.Empty<Guid[]>() : JsonElement.Parse(reader.GetString(7));
        if (id is not null && reader.IsDBNull(6))
            return JsonSerializer.SerializeToUtf8Bytes(new { id, me, viewers, @private = rooms, revision, unchanged = true }, PortaqorJson.Plain);

        var (entries, unread) = ReadEntries(reader, me);
        return JsonSerializer.SerializeToUtf8Bytes(new { id, me, viewers, @private = rooms, revision, entries, unread }, PortaqorJson.Plain);
    }

    private (List<Entry> Entries, int Unread) ReadEntries(NpgsqlDataReader reader, Guid me)
    {
        if (reader.IsDBNull(8)) return ([], 0);
        List<Entry> entries = [];
        var unread = 0;
        var history = Load(reader.GetFieldValue<byte[]>(6));
        var start = history.Start(me);
        var mark = history.Marks.GetValueOrDefault(me);
        var numbers = reader.GetFieldValue<long[]>(8);
        var authors = reader.GetFieldValue<Guid[]>(9);
        var times = reader.GetFieldValue<DateTime[]>(10);
        var values = reader.GetFieldValue<byte[][]>(11);
        for (var i = 0; i < numbers.Length; i++)
        {
            if (numbers[i] <= start) continue;
            if (options.TrackUnread && authors[i] != me && numbers[i] > mark) unread++;
            entries.Add(new Entry(numbers[i] - start, authors[i], JsonElement.Parse(values[i]), options.ShowTime ? times[i] : null));
        }
        return (entries, unread);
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

    private void CheckRecipients(Guid me, Func<Guid, bool> present)
    {
        if (request.Viewers is { } selected && (options.RequireAllRecipients ? !selected.All(present) : !selected.Any(person => person != me && present(person))))
            throw new PortaqorException(ErrorCode.Conflict, "A private recipient has left.") { Reason = "viewer_left" };
    }

    private readonly record struct Group(Guid Me, Guid[] Selected, Guid[] Address, Dictionary<Guid, Guid> Viewers);

    public async Task<byte[]> ApplyAsync(byte[]? data, CancellationToken token)
    {
        var group = await GroupAsync(token);
        var (id, history, participants, starter) = await FindAsync(group.Address, group.Viewers, token);
        CheckAndJoin(id, starter, group.Me, history);

        var opened = request.Action == "open" && id is null;
        var sent = false;
        var marked = false;
        if (opened)
        {
            (id, history) = await OpenAsync(group, token);
        }
        else if (request.Action == "end")
        {
            await EndingAsync(id!.Value, group.Me, token);
            await DeleteAsync(group.Address, token);
            id = null;
        }
        else if (request.Action == "send")
        {
            CheckSend(group, history);
            sent = await AppendAsync(id!.Value, group.Me, history.Last + 1, data!, token);
            if (sent) history = history with { Last = history.Last + 1 };
        }
        else if (request.Through is { } through)
        {
            marked = history.Mark(group.Me, through);
        }

        // A first read is a join even in a private group when an invitation alone does not count.
        if (id is { } current && (opened || marked || sent || !participants.Contains(group.Me)))
            await SaveAsync(current, group, history, participants, sent, token);

        // Return the same projection as a poll, rechecking leases before committing the change.
        return await TryReadAsync(token, id) ?? throw new PortaqorException(ErrorCode.Conflict, "The conversation has ended.");
    }

    private async Task<Group> GroupAsync(CancellationToken token)
    {
        // Only opens need to agree about an absent row. Existing rooms use a row lock.
        if (request.Action == "open")
        {
            await using var take = AtKey("SELECT pg_advisory_xact_lock(hashtextextended('conversation/' || $1 || '/' || $2 || '/' || $3 || '/' || $4, 0))");
            await take.ExecuteNonQueryAsync(token);
        }

        var viewers = await ViewersAsync(token);
        var me = viewers.FirstOrDefault(pair => pair.Value == contact).Key;
        Guid[] selected = request.Viewers is null ? [] : [.. request.Viewers.Append(me).Distinct().Order()];
        CheckViewers(viewers.Count, me, selected.Length);
        return new Group(me, selected, Address(selected), viewers);
    }

    private void CheckAndJoin(Guid? id, Guid? starter, Guid me, History history)
    {
        if (request.Id is { } expected && expected != id) throw new PortaqorException(ErrorCode.Conflict, "The conversation has ended.");
        if (request.Action == "end" && options.End == ConversationEnd.Starter && starter != contact)
            throw new PortaqorException(ErrorCode.Denied, "Only the starter may end this conversation.");

        // The row lock orders a first read with simultaneous sends from this or another instance.
        if (id is null || history.Joined is not { } visits) return;
        if (request.Action is "mark" or "end" && !visits.ContainsKey(me))
            throw new PortaqorException(ErrorCode.Conflict, "Join the conversation first.");
        visits.TryAdd(me, history.Last);
    }

    private async Task<(Guid Id, History History)> OpenAsync(Group group, CancellationToken token)
    {
        var audience = group.Selected;
        if (audience.Any(person => !group.Viewers.ContainsKey(person))) throw new PortaqorException(ErrorCode.Conflict, "A viewer has left.");
        if (audience.Length > 0) await CheckLimitAsync(token);
        if (audience.Length > 0 && audience.Length < options.MinParticipants)
            throw new PortaqorException(ErrorCode.Conflict, "Choose more participants.") { Reason = "too_few_participants" };

        var id = Guid.NewGuid();
        await CheckOpenAsync(id, group.Me, audience, group.Viewers, token);
        if (options.History != ConversationHistory.SinceJoin) return (id, new History([]));
        var joined = new Dictionary<Guid, long> { [group.Me] = 0 };
        if (options.Invitation == ConversationInvitation.JoinWhenInvited)
            foreach (var invited in audience) joined[invited] = 0;
        return (id, new History([], joined));
    }

    private void CheckSend(Group group, History history)
    {
        if (group.Selected.Length > 0) CheckRecipients(group.Me, group.Viewers.ContainsKey);
        var present = history.Joined?.Keys.Count(group.Viewers.ContainsKey)
            ?? (group.Selected.Length == 0 ? group.Viewers.Count : group.Selected.Count(group.Viewers.ContainsKey));
        if (present < options.MinParticipants)
            throw new PortaqorException(ErrorCode.Conflict, "Wait for more participants.") { Reason = "too_few_participants" };
    }

    private async Task SaveAsync(Guid id, Group group, History history, Guid[] previous, bool sent, CancellationToken token)
    {
        var viewers = group.Viewers;
        if (history.Joined is { } joined)
            foreach (var old in joined.Keys.Where(person => !viewers.ContainsKey(person))) joined.Remove(old);
        foreach (var old in history.Marks.Keys.Where(person => !viewers.ContainsKey(person))) history.Marks.Remove(old);

        Guid[] members = group.Selected;
        if (history.Joined is { } visits) members = [.. visits.Keys];
        else if (members.Length == 0) members = [.. viewers.Keys];
        await using var save = SaveRoom(id, group, history, previous, members, sent);
        await save.ExecuteNonQueryAsync(token);
    }

    private NpgsqlCommand SaveRoom(Guid id, Group group, History history, Guid[] previous, Guid[] members, bool sent)
    {
        var content = new NpgsqlParameter<byte[]> { TypedValue = JsonSerializer.SerializeToUtf8Bytes(history, PortaqorJson.Plain) };
        var idle = Parameters.Time(options.IdleAtMost ?? definition.Idle);
        var extend = new NpgsqlParameter<bool> { TypedValue = sent };
        var minimum = Parameters.Number(history.Last == 0 ? 1 : options.MinParticipants);
        // FindAsync holds the room lock. A send or mark without a membership change needs
        // neither the contact union for erasure nor a uniqueness check for every visit.
        if (previous.AsSpan().SequenceEqual(members))
            return AtKey($"""
                UPDATE portaqor.conversation
                   SET content = $6, min_participants = $9,
                       expires_at = CASE WHEN $8 THEN clock_timestamp() + $7 ELSE expires_at END
                 WHERE {Here} AND id = $5
                """, Parameters.Id(id), content, idle, extend, minimum);

        var viewers = group.Viewers;
        // Keep invitations for erasure even if the invitee has not joined. Only members prolong the room.
        var known = group.Selected.Length == 0 ? members : group.Selected;
        Guid[] contacts = [.. known.Where(viewers.ContainsKey).Select(person => viewers[person])];
        Guid[] added = options.ResolveParticipants ? [.. members.Except(previous).Where(viewers.ContainsKey)] : [];
        var save = AtKey(added.Length == 0 ? Save : SaveWithParticipants, Ids(group.Address), Parameters.Id(id), Parameters.Id(contact),
            Ids(members), Ids(contacts), content, idle, extend, minimum);
        if (added.Length > 0)
        {
            save.Parameters.Add(Ids(added));
            save.Parameters.Add(Ids([.. added.Select(viewer => viewers[viewer])]));
        }
        return save;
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

    private async Task<(Guid? Id, History History, Guid[] Participants, Guid? Starter)> FindAsync(Guid[] audience, Dictionary<Guid, Guid> viewers, CancellationToken token)
    {
        await using var command = AtKey($"SELECT id, content, participants, expires_at > clock_timestamp(), min_participants, contact_id FROM portaqor.conversation WHERE {Room} FOR UPDATE", Ids(audience));
        await using var reader = await command.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token))
        {
            var participants = reader.GetFieldValue<Guid[]>(2);
            if (reader.GetBoolean(3) && participants.Count(viewers.ContainsKey) >= reader.GetInt32(4))
                return (reader.GetGuid(0), Load(reader.GetFieldValue<byte[]>(1)), participants, reader.GetGuid(5));
            await reader.CloseAsync();
            await DeleteAsync(audience, token);
        }

        return (null, new History([]), [], null);
    }

    private async Task DeleteAsync(Guid[] audience, CancellationToken token)
    {
        await using var command = AtKey($"DELETE FROM portaqor.conversation WHERE {Room}", Ids(audience));
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<bool> AppendAsync(Guid id, Guid me, long sequence, byte[] data, CancellationToken token)
    {
        // Keep send receipts for the life of the room. A retry never appends or evicts a second entry.
        await using var command = new NpgsqlCommand("""
            WITH receipt AS (
                INSERT INTO portaqor.conversation_send (environment, site, id, contact_id, request)
                VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING RETURNING 1
            ), trim AS (
                DELETE FROM portaqor.conversation_entry
                 WHERE environment = $1 AND site = $2 AND id = $3 AND sequence <= $6 AND EXISTS (SELECT FROM receipt)
            )
            INSERT INTO portaqor.conversation_entry (environment, site, id, sequence, contact_id, viewer_id, data)
            SELECT $1, $2, $3, $7, $4, $8, $9 FROM receipt
            """, connection)
        {
            Parameters =
            {
                Parameters.Text(site.Environment.Name), Parameters.Text(site.Name), Parameters.Id(id), Parameters.Id(contact),
                Parameters.Id(request.Request), Parameters.Number(sequence - (options.KeepAtMost ?? definition.Keep)), Parameters.Number(sequence),
                Parameters.Id(me), new NpgsqlParameter<byte[]> { TypedValue = data },
            },
        };
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    private async Task CheckLimitAsync(CancellationToken token)
    {
        await using var command = AtKey($"""
            SELECT count(*) FROM portaqor.conversation WHERE {Here} AND contact_id = $5
               AND cardinality(audience) > CASE WHEN audience[1] = $6 THEN 2 ELSE 0 END AND expires_at > now()
            """, Parameters.Id(contact), Parameters.Id(Guid.Empty));
        if ((long)(await command.ExecuteScalarAsync(token))! >= options.MaxPrivateConversations) throw new PortaqorException(ErrorCode.Limited, "End a conversation before starting another.");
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
        WITH forgotten AS (
            DELETE FROM portaqor.conversation_control WHERE ctid IN (
                SELECT ctid FROM portaqor.conversation_control WHERE forget_at <= now() LIMIT 1000 FOR UPDATE SKIP LOCKED) RETURNING 1
        ), expired AS (
            DELETE FROM portaqor.conversation_change WHERE ctid IN (
                SELECT ctid FROM portaqor.conversation_change WHERE expires_at <= now() LIMIT 1000 FOR UPDATE SKIP LOCKED) RETURNING 1
        ), rooms AS (
            DELETE FROM portaqor.conversation WHERE ctid = ANY (ARRAY(
                SELECT c.ctid FROM portaqor.conversation c
                 WHERE c.expires_at <= now() OR c.min_participants > (
                     SELECT count(*) FROM (
                         SELECT DISTINCT p.viewer_id FROM portaqor.live_presence p
                          WHERE (p.environment, p.site, p.scope, p.scope_key) = (c.environment, c.site, c.scope, c.scope_key)
                            AND p.expires_at > now() AND p.viewer_id = ANY(c.participants) LIMIT c.min_participants) present)
                 LIMIT 1000 FOR UPDATE SKIP LOCKED))
            RETURNING 1
        )
        SELECT greatest((SELECT count(*) FROM forgotten), (SELECT count(*) FROM expired), (SELECT count(*) FROM rooms))
        """;

    public string Name => "conversations";

    public int Lock => 33;

    public TimeSpan Every => TimeSpan.FromSeconds(2);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Statement, connection);
        return await command.ExecuteScalarAsync(cancellationToken) is 1000L;
    }
}
