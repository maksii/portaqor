using System.Text.Json;
using Npgsql;
using Portaqor.Definitions;

namespace Portaqor.Echo;

internal sealed partial class ConversationStore
{
    // One snapshot of the current visit, policy, membership and counts. Look up the common room by its key and
    // private invitations by this visit. Only metadata and sequence numbers are needed, never the entry data.
    private const string UnreadQuery = $"""
        WITH active AS (
            SELECT DISTINCT ON (contact_id) viewer_id, contact_id FROM portaqor.live_presence
             WHERE {Here} AND expires_at > statement_timestamp()
             ORDER BY contact_id, since, viewer_id LIMIT 1001
        ), people AS MATERIALIZED (
            SELECT (SELECT viewer_id FROM active WHERE contact_id = $5) AS me,
                   ARRAY(SELECT viewer_id FROM active) AS viewers
        ), rooms AS MATERIALIZED (
            SELECT me, cardinality(viewers) AS total, id, audience, convert_from(content, 'UTF8')::jsonb AS metadata
              FROM people LEFT JOIN LATERAL (
                SELECT c.id, c.audience, c.content FROM portaqor.conversation c
                 WHERE {Here} AND $8::boolean AND c.audience = $6::uuid[] AND c.expires_at > statement_timestamp()
                   AND portaqor.conversation_active(c.participants, viewers, c.min_participants)
                UNION ALL
                (WITH mine AS MATERIALIZED (
                    SELECT scope_key, id, audience, content, participants, min_participants FROM portaqor.conversation
                     WHERE $7::int > 0 AND environment = $1 AND site = $2 AND scope = $3
                       AND audience @> ARRAY[me] AND expires_at > statement_timestamp())
                 SELECT c.id, c.audience, c.content FROM mine c
                  WHERE c.scope_key = $4 AND c.audience[1:2] = $6 AND cardinality(c.audience) BETWEEN 4 AND 2 + $7
                    AND portaqor.conversation_active(c.participants, viewers, c.min_participants)
                  ORDER BY c.audience LIMIT 100)
              ) visible ON me IS NOT NULL AND cardinality(viewers) <= $9
        )
        SELECT me, total, audience[3:],
               (SELECT count(*)::int FROM portaqor.conversation_entry e
                 WHERE (e.environment, e.site, e.id) = ($1, $2, rooms.id)
                   AND e.viewer_id <> me
                   AND e.sequence > greatest(coalesce((metadata->'marks'->>me::text)::bigint, 0),
                       CASE WHEN $10::boolean THEN coalesce((metadata->'joined'->>me::text)::bigint, 9223372036854775807) ELSE 0 END))
          FROM rooms ORDER BY audience
        """;

    /// <summary>A badge read never joins a conversation, advances a mark or keeps a conversation alive.</summary>
    public async Task<byte[]> ReadUnreadAsync(CancellationToken token)
    {
        await using var command = AtKey(UnreadQuery, Parameters.Id(contact), Ids(_prefix), Parameters.Number(PrivateLimit),
            new NpgsqlParameter<bool> { TypedValue = options.Audience != ConversationAudience.PrivateOnly },
            Parameters.Number(options.MaxViewers), new NpgsqlParameter<bool> { TypedValue = options.History == ConversationHistory.SinceJoin });
        await using var reader = await command.ExecuteReaderAsync(token);
        var all = 0;
        var groups = new List<GroupCount>();
        while (await reader.ReadAsync(token))
        {
            CheckViewers(reader.GetInt32(1), reader.IsDBNull(0) ? Guid.Empty : reader.GetGuid(0), 0);
            if (reader.IsDBNull(2)) continue;
            var viewers = reader.GetFieldValue<Guid[]>(2);
            var unread = reader.GetInt32(3);
            if (viewers.Length == 0) all = unread;
            else groups.Add(new GroupCount(viewers, unread));
        }

        return JsonSerializer.SerializeToUtf8Bytes(new { all, @private = groups }, PortaqorJson.Plain);
    }

    private sealed record GroupCount(Guid[] Viewers, int Unread);
}
