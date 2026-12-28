using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Removes old events and remembers the newest removed one, so that a page with an older position gets <c>reset</c> and no silent gap.</summary>
internal sealed class EventRetention(IDatabase database, PortaqorSettings settings) : IRetentionTask
{
    private const int Rows = 5000;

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
        await using var command = new NpgsqlCommand(Statement, connection) { Parameters = { Parameters.Time(settings.Retention.StreamEvents), Parameters.Number(Rows) } };
        return await command.ExecuteScalarAsync(cancellationToken) is Rows + 0L;
    }
}

/// <summary>
/// Removes entries of shared state whose time is over and tells pages. Readers never see such an entry, so a late sweep shows nothing wrong.
/// </summary>
internal sealed class StateSweep(IDatabase database, IChangeSignal signal, Registrations registrations) : IRetentionTask
{
    // An entry that was renewed meanwhile stays: PostgreSQL looks at the condition again after it has waited for the row.
    private const string Statement = """
        WITH gone AS (
            DELETE FROM portaqor.shared_state WHERE expires_at < now()
         RETURNING environment, site, name, scope_key
        ), told AS (
            SELECT environment, site, name, environment || CASE WHEN split_part(scope_key, '/', 1) = ANY ($1::text[]) THEN '/*' ELSE '/' || site END
                   || '/scope/' || scope_key AS topic
              FROM gone
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject)
        SELECT environment, min(site), topic, 'state', name FROM told GROUP BY environment, topic, name
        """;

    private readonly string[] _shared = [.. registrations.Scopes.Values.Where(scope => scope.SharedWith.Count > 0).Select(scope => scope.Name)];

    public string Name => "shared state";

    public int Lock => 24;

    public TimeSpan Every => TimeSpan.FromSeconds(2);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Statement, connection) { Parameters = { Parameters.Texts(_shared) } };
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0) signal.Ring(Hints.Event);
        return false;
    }
}

/// <summary>
/// Removes the leases that ran out in scopes that announce changes, and tells their pages: a closed tab after its short wait, and everybody whom an
/// instance that no longer exists has left behind. Leases of the other scopes go with <see cref="TableRetention"/>, a minute later and in silence.
/// </summary>
internal sealed class PresenceSweep(IDatabase database, IChangeSignal signal, Registrations registrations) : IRetentionTask
{
    private const int Rows = 1000;

    private const string Statement = """
        WITH gone AS (
            DELETE FROM portaqor.live_presence WHERE ctid = ANY (ARRAY(
                SELECT ctid FROM portaqor.live_presence WHERE expires_at <= now() AND scope = ANY ($1) ORDER BY expires_at LIMIT $2 FOR UPDATE))
         RETURNING environment, site, scope, scope_key, contact_id
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject)
            SELECT DISTINCT environment, site, environment || '/' || site || '/scope/' || scope || '/' || scope_key, 'presence', scope FROM gone g
             WHERE NOT EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (g.environment, g.site, g.scope, g.scope_key, g.contact_id)
                   AND p.expires_at > now())
         RETURNING 1
        )
        SELECT (SELECT count(*) FROM gone), (SELECT count(*) FROM told)
        """;

    private readonly string[] _announcing = Announcing(registrations);

    public static string[] Announcing(Registrations registrations) => [.. registrations.Scopes.Values.Where(scope => scope.AnnouncesPresence).Select(scope => scope.Name)];

    public string Name => "presence";

    public int Lock => PresenceWriter.Lock;

    // For what an instance has left behind. The writer runs it too, as soon as a tab that it has seen closing is gone for good.
    public TimeSpan Every => TimeSpan.FromMilliseconds(800);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (_announcing.Length == 0) return false;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands = { PresenceWriter.TakeLock(), new NpgsqlBatchCommand(Statement) { Parameters = { Parameters.Texts(_announcing), Parameters.Number(Rows) } } },
        };
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var (gone, told) = (reader.GetInt64(0), reader.GetInt64(1));
        await reader.CloseAsync();
        if (told > 0) signal.Ring(Hints.Event);
        return gone == Rows;
    }
}
