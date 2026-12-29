using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Lease one notification at a time. No connection or room lock stays with the application callback.</summary>
internal sealed class ConversationChanges(IDatabase database, Registrations registrations, IServiceScopeFactory scopes) : IRetentionTask
{
    private const int Batch = 64;

    // Private groups have at most 20 members. Indexed probes avoid reading
    // every viewer on a popular key for each group. Large rooms benefit from a single set comparison.
    internal const string Sweep = """
        WITH changed AS (
            SELECT w.environment,w.site,w.id,missing.refs FROM portaqor.conversation_control w
              CROSS JOIN LATERAL (
                SELECT CASE WHEN cardinality(w.remaining) <= 20 THEN ARRAY(
                    SELECT DISTINCT v FROM unnest(w.remaining) v
                     WHERE (SELECT 1 FROM portaqor.live_presence p
                             WHERE p.viewer_id = v AND p.expires_at > now()
                               AND (p.environment,p.site,p.scope,p.scope_key) = (w.environment,w.site,w.scope,w.scope_key)
                             LIMIT 1) IS NULL)
                ELSE ARRAY(SELECT unnest(w.remaining) EXCEPT
                    SELECT p.viewer_id FROM portaqor.live_presence p
                     WHERE (p.environment,p.site,p.scope,p.scope_key) = (w.environment,w.site,w.scope,w.scope_key)
                       AND p.expires_at > now()) END AS refs
              ) missing
             WHERE w.observe AND w.ended_at IS NULL AND cardinality(w.remaining) > 0 AND cardinality(missing.refs) > 0
             LIMIT 1000 FOR UPDATE OF w SKIP LOCKED
        ), removed AS (
            UPDATE portaqor.conversation_control w SET remaining = ARRAY(SELECT unnest(w.remaining) EXCEPT SELECT unnest(c.refs))
              FROM changed c WHERE (w.environment,w.site,w.id) = (c.environment,c.site,c.id)
            RETURNING w.environment,w.site,w.scope,w.scope_key,w.id,c.refs,w.retention
        )
        INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, viewer, expires_at)
        SELECT environment,site,scope,scope_key,id,'Left',unnest(refs),clock_timestamp() + retention FROM removed
        """;

    // Check delivery order only for a matching target. Otherwise a generic plan can look up
    // earlier events for every queued change belonging to unrelated sites before filtering them.
    internal const string Claim = """
        UPDATE portaqor.conversation_change SET available = now() + interval '30 seconds'
         WHERE number = (
            SELECT e.number FROM portaqor.conversation_change e
             WHERE available <= now() AND expires_at > now()
               AND CASE WHEN (e.environment, e.site, e.scope) IN (SELECT * FROM unnest($1::text[], $2::text[], $3::text[]))
                    THEN NOT EXISTS (
                        SELECT 1 FROM portaqor.conversation_change prior
                         WHERE (prior.environment,prior.site,prior.id) = (e.environment,e.site,e.id) AND prior.number < e.number)
                    ELSE false END
             ORDER BY number LIMIT 1 FOR UPDATE SKIP LOCKED)
        RETURNING number, environment, site, scope, scope_key, id, kind, at, viewer
        """;

    // A worker sharing this database must not take another site's events or send them to its own handler.
    private readonly Targets _targets = Subscriptions(registrations);

    private sealed record Targets(string[] Environments, string[] Sites, string[] Names);

    private static Targets Subscriptions(Registrations registrations)
    {
        var targets = (from scope in registrations.Scopes.Values
                       where scope.Conversation is { Choose: not null } or { Options.OnChange: not null }
                       from site in scope.Sites.Union(scope.SharedWith)
                       select (Environment: site.Environment.Name, Site: site.Name, Scope: scope.Name)).ToArray();
        return new([.. targets.Select(t => t.Environment)], [.. targets.Select(t => t.Site)], [.. targets.Select(t => t.Scope)]);
    }

    public string Name => "conversation changes";
    public int Lock => 34;
    public TimeSpan Every => TimeSpan.FromSeconds(1);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (_targets.Names.Length == 0) return false;
        for (var i = 0; i < Batch; i++)
        {
            if (await TakeAsync(i == 0, cancellationToken) is not { } change) return false;
            var done = false;
            try
            {
                if (registrations.Scopes.GetValueOrDefault(change.Address.Scope)?.Conversation is { } definition)
                {
                    var options = definition.Choose is { } choose ? choose(change.Address) : definition.Options;
                    if (options?.OnChange is { } notify && options.Problem(definition.Keep, definition.Idle) is null)
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(15));
                        await using var scope = scopes.CreateAsyncScope();
                        await notify(scope.ServiceProvider, change, timeout.Token).WaitAsync(timeout.Token);
                    }
                }

                done = true;
            }
            finally
            {
                await using var connection = await database.OpenAsync(cancellationToken);
                await using var command = new NpgsqlCommand(done
                    ? "DELETE FROM portaqor.conversation_change WHERE number = $1"
                    : "UPDATE portaqor.conversation_change SET available = now() + interval '2 seconds' WHERE number = $1", connection)
                {
                    Parameters = { Parameters.Number(change.Number) },
                };
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        return true;
    }

    private async Task<ConversationChange?> TakeAsync(bool checkDepartures, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var batch = new NpgsqlBatch(connection);
        if (checkDepartures) batch.BatchCommands.Add(new NpgsqlBatchCommand(Sweep));
        batch.BatchCommands.Add(new NpgsqlBatchCommand(Claim)
        {
            Parameters = { Parameters.Texts(_targets.Environments), Parameters.Texts(_targets.Sites), Parameters.Texts(_targets.Names) },
        });
        await using var row = await batch.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        return new ConversationChange(row.GetInt64(0), new ConversationAddress(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4)),
            row.GetGuid(5), Enum.Parse<ConversationChangeKind>(row.GetString(6)), row.GetFieldValue<DateTimeOffset>(7), row.IsDBNull(8) ? null : row.GetGuid(8));
    }
}
