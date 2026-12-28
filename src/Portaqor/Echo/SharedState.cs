using System.Text.Json;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <inheritdoc cref="ISharedState"/>
/// <remarks>
/// An entry of a scope that several sites share is stored once, at the first of these sites by name. So everybody reads and locks the same row.
/// </remarks>
internal sealed class SharedState(CallState call, Registrations registrations, CallScopes scopes, IDatabase database, WorkUnits units) : ISharedState
{
    private const string Read = """
        SELECT site, entry_key, value FROM portaqor.shared_state
         WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND scope_key = $4 AND expires_at > now()
        """;

    /// <summary>Announces only a changed value or owner. A heartbeat that extends the time is silent and changes no index.</summary>
    // The proposed INSERT time can precede a row lock wait. Compute the expiry again on each conflict.
    private const string Set = """
        WITH s AS (
            INSERT INTO portaqor.shared_state AS t (environment, site, name, scope_key, entry_key, contact_id, owner, value, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, clock_timestamp() + $9)
            ON CONFLICT (environment, site, name, scope_key, entry_key) DO UPDATE
               SET value = excluded.value, contact_id = excluded.contact_id, owner = excluded.owner, expires_at = clock_timestamp() + $9,
                   changed_at = CASE WHEN t.value IS DISTINCT FROM excluded.value OR t.owner IS DISTINCT FROM excluded.owner
                                       OR t.expires_at < clock_timestamp() THEN now() ELSE t.changed_at END
         RETURNING changed_at
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id)
        SELECT $1, $2, $10, 'state', $3, $6 FROM s WHERE changed_at = now()
        """;

    /// <summary>One row means that the entry is held now.</summary>
    private const string TrySet = """
        WITH s AS (
            INSERT INTO portaqor.shared_state AS t (environment, site, name, scope_key, entry_key, contact_id, owner, value, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, clock_timestamp() + $9)
            ON CONFLICT (environment, site, name, scope_key, entry_key) DO UPDATE
               SET value = excluded.value, contact_id = excluded.contact_id, owner = excluded.owner, expires_at = clock_timestamp() + $9,
                   changed_at = CASE WHEN t.value IS DISTINCT FROM excluded.value OR t.owner IS DISTINCT FROM excluded.owner
                                       OR t.expires_at < clock_timestamp() THEN now() ELSE t.changed_at END
             WHERE t.owner = excluded.owner OR t.expires_at < clock_timestamp()
         RETURNING changed_at
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id)
            SELECT $1, $2, $10, 'state', $3, $6 FROM s WHERE changed_at = now()
        )
        SELECT 1 FROM s
        """;

    /// <summary>For a system that works for several sites: all of them or none.</summary>
    private const string HoldsAll = """
        SELECT portaqor.require((
            SELECT count(*) FROM portaqor.shared_state
             WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND scope_key = $4 AND entry_key = $5 AND owner = $6) = $7, 'PQ004')
        """;

    // A conflicting DELETE can leave INSERT with a timestamp calculated before the wait. An earlier site may
    // also have waited on a later one. Repair those leases in the same batch, without rewriting normal heartbeats.
    private const string RenewAfterWait = """
        UPDATE portaqor.shared_state SET expires_at = clock_timestamp() + $7
         WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND scope_key = $4 AND entry_key = $5 AND owner = $6
           AND expires_at < clock_timestamp() + $7 - interval '10 milliseconds'
        """;

    private const string Remove = """
        WITH gone AS (
            DELETE FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND scope_key = $4 AND entry_key = $5
         RETURNING 1
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject) SELECT $1, $2, $6, 'state', $3 FROM gone
        """;

    /// <summary>One event for all entries, and none without an entry. Locked in one order, so two of them cannot wait for each other.</summary>
    private const string Clear = """
        WITH entries AS (
            SELECT entry_key FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND scope_key = $4
             ORDER BY entry_key FOR UPDATE
        ), gone AS (
            DELETE FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND scope_key = $4 AND entry_key IN (SELECT entry_key FROM entries)
         RETURNING 1
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject) SELECT $1, $2, $5, 'state', $3 WHERE EXISTS (SELECT 1 FROM gone)
        """;

    public async Task<IReadOnlyDictionary<string, TValue>> GetAsync<TValue>(string name, ScopeKey key, CancellationToken cancellationToken) where TValue : class
    {
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var found = new List<(string Site, string Entry, TValue Value)>();
        try
        {
            using var measurement = call.Timings.Measure(CallPart.Database);
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(Read, connection)
            {
                Parameters = { Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(name), Parameters.Text(state.Scope) },
            };
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                found.Add((reader.GetString(0), reader.GetString(1), JsonSerializer.Deserialize<TValue>(reader.GetFieldValue<byte[]>(2), PortaqorJson.Plain)!));
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }

        // The same entry can exist on several sites of a system. The first site counts.
        var entries = new Dictionary<string, TValue>(StringComparer.Ordinal);
        foreach (var site in state.Sites)
        {
            foreach (var entry in found.Where(entry => entry.Site == site.Name)) entries.TryAdd(entry.Entry, entry.Value);
        }

        return entries;
    }

    public async Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var content = Content(state, entry, value);
        await call.SaveAsync("change of shared state", work =>
        {
            foreach (var site in state.InLockOrder) work.Add(WorkPhase.Write, Set, Values(state, site, entry, content));
            FinishWrite(work, state, entry);
            work.Ring(Hints.Event);
        }, cancellationToken);
    }

    public async Task<bool> TrySetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var content = Content(state, entry, value);
        var isHeld = false;
        // Not in the unit of work of the handler: the answer is needed now, and it must not hold the row until the handler has ended.
        var work = units.Begin(call.Lease);
        // The same owner can set it twice.
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        foreach (var site in state.InLockOrder)
            work.Add(WorkPhase.Write, TrySet, Values(state, site, entry, content), async (reader, token) => isHeld = await reader.ReadAsync(token));
        if (state.Sites.Count > 1)
        {
            work.Add(WorkPhase.Write, HoldsAll,
            [
                Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(name), Parameters.Text(state.Scope),
                Parameters.Text(entry), Parameters.Text(OriginatorText.Of(call)), Parameters.Number((long)state.Sites.Count),
            ]);
        }

        FinishWrite(work, state, entry);
        work.Ring(Hints.Event);
        try
        {
            await call.CommitAsync(work, cancellationToken);
            return isHeld;
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Conflict)
        {
            return false;
        }
        catch (CommitUnknownException exception)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "It is not known whether the entry was set. It ends by itself.", exception);
        }
    }

    private void FinishWrite(UnitOfWork work, OpenState state, string entry) =>
        work.Add(WorkPhase.Write, RenewAfterWait,
        [
            Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(state.Definition.Name),
            Parameters.Text(state.Scope), Parameters.Text(entry), Parameters.Text(OriginatorText.Of(call)), Parameters.Time(state.Definition.ExpiresAfter),
        ]);

    public async Task RemoveAsync(string name, ScopeKey key, string entry, CancellationToken cancellationToken)
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, null, cancellationToken);
        CheckEntry(entry);
        await call.SaveAsync("change of shared state", work =>
        {
            foreach (var site in state.InLockOrder)
            {
                work.Add(WorkPhase.Write, Remove,
                [
                    Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(name), Parameters.Text(state.Scope), Parameters.Text(entry),
                    Parameters.Text(state.TopicOf(site)),
                ]);
            }

            work.Ring(Hints.Event);
        }, cancellationToken);
    }

    public async Task ClearAsync(string name, ScopeKey key, CancellationToken cancellationToken)
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, null, cancellationToken);
        await call.SaveAsync("change of shared state", work =>
        {
            foreach (var site in state.InLockOrder)
            {
                work.Add(WorkPhase.Write, Clear,
                [
                    Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(name), Parameters.Text(state.Scope), Parameters.Text(state.TopicOf(site)),
                ]);
            }

            work.Ring(Hints.Event);
        }, cancellationToken);
    }

    /// <summary>Finds the registration and asks its rule.</summary>
    private async Task<OpenState> OpenAsync(string name, ScopeKey key, Type? type, CancellationToken cancellationToken)
    {
        var definition = registrations.States.GetValueOrDefault(name) ?? throw new InvalidOperationException($"The state '{name}' is not registered.");
        if (type is not null && type != definition.Content.Type)
            throw new InvalidOperationException($"The state '{name}' is registered with {definition.Content.Type.Name}, not {type.Name}.");
        CallScopes.CheckKey(definition.Scope, key);
        var sites = scopes.Sites(definition.Scope);
        await scopes.AllowAsync(definition.Scope, key, cancellationToken);
        return new OpenState(definition, key, definition.Scope.SharedWith.Count > 0 ? [HomeOf(definition.Scope, sites[0].Environment)] : sites);
    }

    private List<NpgsqlParameter> Values(OpenState state, SiteRuntime site, string entry, byte[] content) =>
    [
        Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(state.Definition.Name), Parameters.Text(state.Scope), Parameters.Text(entry),
        Parameters.Id(call.Originator.ContactId), Parameters.Text(OriginatorText.Of(call)), Parameters.Json(content), Parameters.Time(state.Definition.ExpiresAfter),
        Parameters.Text(state.TopicOf(site)),
    ];

    private static byte[] Content(OpenState state, string entry, object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        CheckEntry(entry);
        return EventPublisher.Limited(state.Definition.Content.Write(value), state.Definition.Name);
    }

    private static void CheckEntry(string entry)
    {
        if (!Names.IsScopeKey(entry)) throw new PortaqorException(ErrorCode.Invalid, "The name of an entry has 1 to 64 letters, digits, '_' or '-'.");
    }

    private static SiteRuntime HomeOf(ScopeDefinition scope, EnvironmentRuntime environment) =>
        scope.Sites.Concat(scope.SharedWith).Where(site => site.Environment == environment).MinBy(site => site.Name, StringComparer.Ordinal)!;

    /// <param name="Definition">The registration.</param>
    /// <param name="Key">The checked key.</param>
    /// <param name="Sites">Where the entries are stored, in the order of the call.</param>
    private sealed record OpenState(StateDefinition Definition, ScopeKey Key, IReadOnlyList<SiteRuntime> Sites)
    {
        public string Environment => Sites[0].Environment.Name;

        /// <summary>Everybody locks in this order, so two systems cannot wait for each other.</summary>
        public IEnumerable<SiteRuntime> InLockOrder => Sites.OrderBy(site => site.Name, StringComparer.Ordinal);

        /// <summary>The scope and its key as they are stored.</summary>
        public string Scope => $"{Definition.Scope.Name}/{Key.Value}";

        public string TopicOf(SiteRuntime site) => Topics.Scope(site, Definition.Scope.SharedWith.Count > 0, Definition.Scope.Name, Key);
    }
}
