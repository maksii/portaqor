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
