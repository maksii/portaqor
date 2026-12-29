using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Lease one notification at a time. No connection or room lock stays with the application callback.</summary>
internal sealed class ConversationChanges(IDatabase database, Registrations registrations, IServiceScopeFactory scopes) : IRetentionTask
{
    private const int Batch = 64;
    private const string Sweep = """
        WITH forgotten AS (
            DELETE FROM portaqor.conversation_control WHERE ctid IN (
                SELECT ctid FROM portaqor.conversation_control WHERE forget_at <= now() LIMIT 1000 FOR UPDATE SKIP LOCKED)
        ), expired AS (
            DELETE FROM portaqor.conversation_change WHERE ctid IN (
                SELECT ctid FROM portaqor.conversation_change WHERE expires_at <= now() LIMIT 1000 FOR UPDATE SKIP LOCKED)
        ), changed AS (
            SELECT w.*, missing.refs FROM portaqor.conversation_control w
              CROSS JOIN LATERAL (
                SELECT ARRAY(SELECT unnest(w.remaining) EXCEPT
                    SELECT p.viewer_id FROM portaqor.live_presence p
                     WHERE (p.environment,p.site,p.scope,p.scope_key) = (w.environment,w.site,w.scope,w.scope_key)
                       AND p.expires_at > now()) refs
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

    private const string Claim = """
        UPDATE portaqor.conversation_change SET available = now() + interval '30 seconds'
         WHERE number = (
            SELECT e.number FROM portaqor.conversation_change e
             WHERE available <= now() AND expires_at > now() AND NOT EXISTS (
                 SELECT 1 FROM portaqor.conversation_change prior
                  WHERE (prior.environment,prior.site,prior.id) = (e.environment,e.site,e.id) AND prior.number < e.number)
             ORDER BY number LIMIT 1 FOR UPDATE SKIP LOCKED)
        RETURNING number, environment, site, scope, scope_key, id, kind, at, viewer
        """;

    public string Name => "conversation changes";
    public int Lock => 34;
    public TimeSpan Every => TimeSpan.FromSeconds(1);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (!registrations.Scopes.Values.Any(s => s.Conversation is not null)) return false;
        await using (var connection = await database.OpenAsync(cancellationToken))
        await using (var sweep = new NpgsqlCommand(Sweep, connection))
            await sweep.ExecuteNonQueryAsync(cancellationToken);
        for (var i = 0; i < Batch; i++)
        {
            if (await TakeAsync(cancellationToken) is not { } change) return false;
            var done = false;
            try
            {
                if (registrations.Scopes.GetValueOrDefault(change.Address.Scope)?.Conversation is { } definition)
                {
                    var options = definition.Choose is { } choose ? choose(change.Address) : definition.Options;
                    if (options?.OnChange is { } notify)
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

    private async Task<ConversationChange?> TakeAsync(CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(Claim, connection);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        return new ConversationChange(row.GetInt64(0), new ConversationAddress(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4)),
            row.GetGuid(5), Enum.Parse<ConversationChangeKind>(row.GetString(6)), row.GetFieldValue<DateTimeOffset>(7), row.IsDBNull(8) ? null : row.GetGuid(8));
    }
}
