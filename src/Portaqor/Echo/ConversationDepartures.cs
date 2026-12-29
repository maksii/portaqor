using Npgsql;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Finish opt-in rooms when a page leaves, without waiting for the crash-recovery sweep.</summary>
internal sealed class ConversationDepartures(Registrations registrations, IDatabase database, TimeProvider time)
{
    // Do not retain contacts here. Coalesce keys due at the same time and bound memory even during mass reconnects.
    // The regular sweep also covers overload, contention and a process lost before its timers fire.
    private const int PendingLimit = 4096;
    private readonly PriorityQueue<ConversationAddress, long> _pending = new();
    private readonly HashSet<string> _scopes = registrations.Scopes.Values
        .Where(scope => scope.Conversation is { Choose: not null } or { Options.MinParticipants: > 1 })
        .Select(scope => scope.Name).ToHashSet(StringComparer.Ordinal);

    public long Next => _pending.TryPeek(out _, out var at) ? at : long.MaxValue;

    // Run after the lease changes in the same transaction. Another tab or another instance can still have a lease.
    public void AddImmediate(NpgsqlBatch batch, KeyValuePair<Viewer, Lease>[] group, long now)
    {
        if (_scopes.Count == 0) return;
        HashSet<ConversationAddress>? keys = null;
        foreach (var (viewer, lease) in group)
            if (!lease.IsOpen && lease.Until <= now && _scopes.Contains(viewer.Scope))
                (keys ??= []).Add(Address(viewer));
        if (keys is not null) batch.BatchCommands.Add(Delete(keys));
    }

    // PostgreSQL starts counting the remaining lease at some point before this batch completes.
    public void Schedule(KeyValuePair<Viewer, Lease>[] group, long started)
    {
        if (_scopes.Count == 0) return;
        var completed = time.GetTimestamp();
        foreach (var (viewer, lease) in group)
        {
            if (_pending.Count >= PendingLimit) break;
            if (!lease.IsOpen && lease.Until > started && _scopes.Contains(viewer.Scope))
                _pending.Enqueue(Address(viewer), completed + (lease.Until - started));
        }
    }

    public async Task ExpireAsync(CancellationToken token)
    {
        var now = time.GetTimestamp();
        if (Next > now) return;
        var keys = new HashSet<ConversationAddress>();
        while (Next <= now && keys.Count < 1000) keys.Add(_pending.Dequeue());
        await using var connection = await database.OpenAsync(token);
        // Let any lease transfer already under way on another instance finish before checking.
        await using var batch = new NpgsqlBatch(connection) { BatchCommands = { PresenceWriter.TakeLock(), Delete(keys) } };
        await batch.ExecuteNonQueryAsync(token);
    }

    private static ConversationAddress Address(Viewer viewer) => new(viewer.Environment, viewer.Site, viewer.Scope, viewer.Key);

    private static NpgsqlBatchCommand Delete(HashSet<ConversationAddress> keys) => new("""
        WITH affected AS MATERIALIZED (
            SELECT k.*, ARRAY(SELECT p.viewer_id FROM portaqor.live_presence p
                                WHERE (p.environment, p.site, p.scope, p.scope_key) = (k.environment, k.site, k.scope, k.scope_key)
                                  AND p.expires_at > statement_timestamp()) AS viewers
              FROM unnest($1::text[], $2::text[], $3::text[], $4::text[]) k(environment, site, scope, scope_key)
        )
        DELETE FROM portaqor.conversation WHERE ctid = ANY (ARRAY(
            SELECT c.ctid FROM affected k JOIN portaqor.conversation c USING (environment, site, scope, scope_key)
             WHERE c.min_participants > 1 AND NOT portaqor.conversation_active(c.participants, k.viewers, c.min_participants)
             LIMIT 1000 FOR UPDATE OF c SKIP LOCKED))
        """)
    {
        Parameters =
        {
            Parameters.Texts([.. keys.Select(key => key.Environment)]), Parameters.Texts([.. keys.Select(key => key.Site)]),
            Parameters.Texts([.. keys.Select(key => key.Scope)]), Parameters.Texts([.. keys.Select(key => key.Key)]),
        },
    };
}
