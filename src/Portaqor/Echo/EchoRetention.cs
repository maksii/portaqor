using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Removes old events and remembers the newest removed one, so that a page with an older position gets <c>reset</c> and no silent gap.</summary>
internal sealed class EventRetention(IDatabase database, PortaqorSettings settings) : IRetentionTask
{
    private const int Rows = 5000;

    // A withdrawn or short-lived message is intentionally absent. Do not move the floor past unrelated events.
    private const string Expired = """
        DELETE FROM portaqor.event WHERE ctid = ANY (ARRAY(
            SELECT ctid FROM portaqor.event WHERE expires_at <= now() ORDER BY expires_at LIMIT $1 FOR UPDATE SKIP LOCKED))
        """;

    // It looks only at the first rows of the primary key, so it never scans the table. Events are never updated, so ctid is safe.
    private const string Statement = """
        WITH gone AS (
            DELETE FROM portaqor.event WHERE ctid = ANY (ARRAY(
                SELECT row_at FROM (SELECT ctid AS row_at, created_at FROM portaqor.event ORDER BY tx, seq LIMIT $2) first
                 WHERE created_at < now() - $1))
         RETURNING tx, seq
        ), newest AS (
            SELECT tx, seq FROM gone ORDER BY tx DESC, seq DESC LIMIT 1
        ), floor AS (
            UPDATE portaqor.deployment d SET floor_tx = n.tx, floor_seq = n.seq
              FROM newest n WHERE (n.tx, n.seq) > (d.floor_tx, d.floor_seq)
        )
        SELECT count(*) FROM gone
        """;

    public string Name => "events";

    public int Lock => 23;

    public TimeSpan Every => TimeSpan.FromSeconds(10);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = connection.CreateBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Expired) { Parameters = { Parameters.Number(Rows) } });
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Statement) { Parameters = { Parameters.Time(settings.Retention.StreamEvents), Parameters.Number(Rows) } });
        var removed = await batch.ExecuteScalarAsync(cancellationToken);
        return removed is Rows + 0L || batch.BatchCommands[0].RecordsAffected == Rows;
    }
}

/// <summary>
/// Removes entries of shared state whose time is over and tells pages. Readers never see such an entry, so a late sweep shows nothing wrong.
/// </summary>
internal sealed class StateSweep(IDatabase database, IChangeSignal signal, Registrations registrations) : IRetentionTask
{
    // An entry that was renewed meanwhile stays: PostgreSQL looks at the condition again after it has waited for the row.
    private const string Statement = $"""
        WITH gone AS (
            DELETE FROM portaqor.shared_state s WHERE expires_at <= now() OR (viewers IS NOT NULL AND {SharedState.MissingVisit})
         RETURNING environment, site, name, scope_key, audience
        ), temporary AS (
            DELETE FROM portaqor.ephemeral_state s WHERE expires_at <= now() OR (viewers IS NOT NULL AND {SharedState.MissingVisit})
         RETURNING environment, site, name, scope_key, audience
        ), told AS (
            SELECT environment, site, name, audience, environment ||
                   CASE WHEN audience IS NOT NULL THEN '/' || site || '/audience/'
                        WHEN split_part(scope_key, '/', 1) = ANY ($1::text[]) THEN '/*/scope/' ELSE '/' || site || '/scope/' END || scope_key AS topic
              FROM (SELECT environment, site, name, ltrim(scope_key, '!') AS scope_key, audience FROM gone
                    UNION ALL SELECT environment, site, name, ltrim(scope_key, '!'), audience FROM temporary) all_gone
             WHERE left(scope_key, 1) <> '/' AND name <> ALL ($2::text[])
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, state_audience)
        SELECT environment, min(site), topic, CASE WHEN audience IS NULL THEN 'state' ELSE 'private-state' END, name, audience
          FROM told GROUP BY environment, topic, name, audience
        """;

    private readonly string[] _shared = [.. registrations.Scopes.Values.Where(scope => scope.SharedWith.Count > 0).Select(scope => scope.Name)];

    private readonly string[] _quiet = [.. registrations.States.Values.Where(state => !state.Options.AnnounceChanges).Select(state => state.Name)];

    public string Name => "shared state";

    public int Lock => 24;

    public TimeSpan Every => TimeSpan.FromSeconds(2);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Statement, connection) { Parameters = { Parameters.Texts(_shared), Parameters.Texts(_quiet) } };
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0) signal.Ring(Hints.Event);
        return false;
    }
}

/// <summary>
/// Removes the leases that ran out in scopes that announce changes, and tells their pages: a closed tab after its short wait, and everybody whom an
/// instance that no longer exists has left behind. The same for the details of a page that is gone. Leases of the other scopes go with <see cref="TableRetention"/>, a minute later and in silence.
/// </summary>
internal sealed class PresenceSweep(IDatabase database, IChangeSignal signal, Registrations registrations, IInstance instance) : IRetentionTask
{
    private const int Rows = 1000;

    private const string Statement = """
        WITH gone AS (
            DELETE FROM portaqor.live_presence WHERE ctid = ANY (ARRAY(
                SELECT ctid FROM portaqor.live_presence WHERE expires_at <= now() AND scope = ANY ($1) ORDER BY expires_at LIMIT $2 FOR UPDATE))
         RETURNING environment, site, scope, scope_key, contact_id
        ), silent AS (
            DELETE FROM portaqor.live_presence_detail WHERE ctid = ANY (ARRAY(
                SELECT ctid FROM portaqor.live_presence_detail WHERE expires_at <= now() AND scope = ANY ($1) ORDER BY expires_at LIMIT $2 FOR UPDATE))
         RETURNING environment, site, scope, scope_key, contact_id, page_id, details, set_at
        ), changed AS (
            SELECT environment, site, scope, scope_key FROM gone g
             WHERE NOT EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (g.environment, g.site, g.scope, g.scope_key, g.contact_id)
                   AND p.expires_at > now())
            UNION
            -- The contact is still there and shows something else now. The arrival or departure of a contact says enough by itself.
            SELECT environment, site, scope, scope_key FROM silent s
             WHERE scope = ANY ($3::text[]) AND EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (s.environment, s.site, s.scope, s.scope_key, s.contact_id)
                   AND p.expires_at > now())
               AND NOT EXISTS (
                SELECT 1 FROM portaqor.live_presence_detail d
                 WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id) = (s.environment, s.site, s.scope, s.scope_key, s.contact_id)
                   AND d.expires_at > now() AND ((d.set_at, d.page_id) > (s.set_at, s.page_id) OR d.details = s.details))
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject)
            SELECT environment, site, environment || '/' || site || '/scope/' || scope || '/' || scope_key, 'presence', scope FROM changed
         RETURNING 1
        )
        SELECT greatest((SELECT count(*) FROM gone), (SELECT count(*) FROM silent)), (SELECT count(*) FROM told)
        """;

    /// <summary>
    /// Who is on the instances that tell nobody about it, for each key. $1 scopes. One of them ends without a word, and its leases with it.
    /// </summary>
    private const string Silent = """
        SELECT p.environment, p.site, p.scope, p.scope_key, md5(string_agg(DISTINCT p.contact_id::text, ',' ORDER BY p.contact_id::text))
          FROM portaqor.live_presence p JOIN portaqor.instance i ON i.id = p.instance_id
         WHERE p.scope = ANY ($1) AND NOT p.scope = ANY (i.announces) AND p.expires_at > now()
         GROUP BY 1, 2, 3, 4
        """;

    private const string Tell = """
        INSERT INTO portaqor.event (environment, site, topic, kind, subject)
        SELECT environment, site, environment || '/' || site || '/scope/' || scope || '/' || scope_key, 'presence', scope
          FROM unnest($1::text[], $2::text[], $3::text[], $4::text[]) AS c (environment, site, scope, scope_key)
        """;

    private readonly string[] _announcing = Announcing(registrations);
    private readonly string[] _details = [.. registrations.Scopes.Values.Where(scope => scope.AnnouncesDetails).Select(scope => scope.Name)];

    /// <summary>The answer of <see cref="Silent"/> that this instance has seen last.</summary>
    private Dictionary<(string Environment, string Site, string Scope, string Key), string> _silent = [];

    public static string[] Announcing(Registrations registrations) => [.. registrations.Scopes.Values.Where(scope => scope.AnnouncesPresence).Select(scope => scope.Name)];

    public string Name => "presence";

    public int Lock => PresenceWriter.Lock;

    // For what an instance has left behind. The writer runs it too, as soon as a tab that it has seen closing is gone for good.
    public TimeSpan Every => TimeSpan.FromMilliseconds(800);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (_announcing.Length == 0) return false;
        await TellForOthersAsync(cancellationToken);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands = { PresenceWriter.TakeLock(), new NpgsqlBatchCommand(Statement) { Parameters = { Parameters.Texts(_announcing), Parameters.Number(Rows), Parameters.Texts(_details) } } },
        };
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var (gone, told) = (reader.GetInt64(0), reader.GetInt64(1));
        await reader.CloseAsync();
        if (told > 0) signal.Ring(Hints.Event);
        return gone == Rows;
    }

    /// <summary>
    /// During an upgrade an older instance opens and closes pages in silence. Every instance compares with what it has seen itself, so a change can be told
    /// twice but never not at all.
    /// </summary>
    private async Task TellForOthersAsync(CancellationToken cancellationToken)
    {
        if (instance.SilentScopes.Count == 0 && _silent.Count == 0) return;
        var now = new Dictionary<(string, string, string, string), string>();
        await using var connection = await database.OpenAsync(cancellationToken);
        await using (var ask = new NpgsqlCommand(Silent, connection) { Parameters = { Parameters.Texts(_announcing) } })
        await using (var reader = await ask.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) now[(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3))] = reader.GetString(4);
        }

        (string Environment, string Site, string Scope, string Key)[] changed = [.. now.Keys.Union(_silent.Keys).Where(key => now.GetValueOrDefault(key) != _silent.GetValueOrDefault(key))];
        if (changed.Length > 0)
        {
            await using var tell = new NpgsqlCommand(Tell, connection)
            {
                Parameters =
                {
                    Parameters.Texts([.. changed.Select(key => key.Environment)]), Parameters.Texts([.. changed.Select(key => key.Site)]),
                    Parameters.Texts([.. changed.Select(key => key.Scope)]), Parameters.Texts([.. changed.Select(key => key.Key)]),
                },
            };
            await tell.ExecuteNonQueryAsync(cancellationToken);
            signal.Ring(Hints.Event);
        }

        // Only now: after an error the next look tells them.
        _silent = now;
    }
}
