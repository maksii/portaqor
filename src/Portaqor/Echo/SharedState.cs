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
    // A prepared command can run on either table. Build the two fixed texts only once.
    internal sealed class Statement(string sql)
    {
        public string Durable { get; } = sql;
        public string Temporary { get; } = sql.Replace("portaqor.shared_state", "portaqor.ephemeral_state", StringComparison.Ordinal);
    }

    // Inline the visit check for reads, updates and maintenance. Even one entry may depend on many visits.
    internal const string MissingVisit = """
        EXISTS (SELECT 1 FROM unnest(s.viewers) AS v(id)
                WHERE NOT EXISTS (
                    SELECT 1 FROM portaqor.live_presence p
                     WHERE (p.environment, p.site, p.scope, p.scope_key, p.viewer_id) =
                           (s.environment, s.site, split_part(ltrim(s.scope_key, '!'), '/', 1), split_part(s.scope_key, '/', 2), v.id)
                       AND p.expires_at > statement_timestamp()))
        """;

    private const string Accessible = """
        ((audience IS NULL AND NOT $8) OR $5 OR ($6::uuid IS NOT NULL AND
                ((audience->'contacts') ? $6::uuid::text OR (audience->'roles') ?| $7)))
        """;

    private const string AtKey = $"""
          FROM portaqor.shared_state s
         WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND ltrim(scope_key, '!') = $4 AND expires_at > now()
           AND (viewers IS NULL OR NOT {MissingVisit})
        """;

    // Filter hidden entries before checking their visits or transferring their names. Only an update must
    // distinguish an absent entry from a denied one, to avoid creating a replacement for a hidden value.
    internal static readonly Statement Read = new($"""
        SELECT site, entry_key, value {AtKey} AND {Accessible}
        """);

    private static readonly Statement Find = new($"""
        SELECT CASE WHEN {Accessible} THEN value END, xmin::text {AtKey} AND entry_key = $9
        """);

    /// <summary>A heartbeat with the same value, owner and audience is silent. Recompute the expiry after a row lock wait.</summary>
    private const string Upsert = """
        WITH s AS (
            INSERT INTO portaqor.shared_state AS t (environment, site, name, scope_key, entry_key, contact_id, owner, value, expires_at, audience, viewers, appended)
            VALUES ($1, $2, $3, CASE WHEN $11::jsonb IS NOT NULL OR $12 THEN '!' || $4 ELSE $4 END, $5, $6, $7, $8, clock_timestamp() + $9, $11,
                    CASE WHEN $12 THEN portaqor.state_viewers($1, $2, $4, $6, $11) END, false)
            ON CONFLICT (environment, site, name, ltrim(scope_key, '!'), entry_key) DO UPDATE
               SET scope_key = excluded.scope_key, value = excluded.value, contact_id = excluded.contact_id, owner = excluded.owner, expires_at = clock_timestamp() + $9,
                   audience = excluded.audience, viewers = excluded.viewers, appended = false,
                   changed_at = CASE WHEN (t.value, t.owner, t.audience, t.viewers) IS DISTINCT FROM
                                          (excluded.value, excluded.owner, excluded.audience, excluded.viewers)
                                       OR t.expires_at <= clock_timestamp() THEN now() ELSE t.changed_at END
        """;

    private const string Expired = """
        t.expires_at <= clock_timestamp() OR (t.viewers IS NOT NULL AND NOT portaqor.state_present(t.environment, t.site, t.scope_key, t.viewers))
        """;

    private const string AnnounceWrite = """

         RETURNING changed_at, audience
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id, state_audience)
            SELECT $1, $2, CASE WHEN audience IS NULL THEN $10 ELSE $1 || '/' || $2 || '/audience/' || $4 END,
                   CASE WHEN audience IS NULL THEN 'state' ELSE 'private-state' END, $3, $6, audience
              FROM s WHERE changed_at = now() AND $10 IS NOT NULL
        )
        SELECT 1 FROM s
        """;

    private static readonly Statement Set = new(Upsert + AnnounceWrite);
    private static readonly Statement TrySet = new(Upsert + " WHERE (t.owner = excluded.owner AND t.audience IS NULL) OR " + Expired + AnnounceWrite);
    private static readonly Statement AddOnly = new(Upsert + " WHERE " + Expired + AnnounceWrite);

    /// <summary>Compare the row version. A change of audience or visit must force a fresh permission check.</summary>
    private static readonly Statement Replace = new($"""
        WITH s AS (
            UPDATE portaqor.shared_state AS s
               SET value = $8, contact_id = $6, owner = $7, expires_at = clock_timestamp() + $9,
                   -- An update can carry forward the earlier authors' data. Keep every visit that still protects it.
                   viewers = CASE WHEN viewers IS NULL OR $6::uuid IS NULL OR contact_id = $6 THEN viewers
                                  ELSE ARRAY(SELECT DISTINCT unnest(viewers || portaqor.state_viewers(environment, site, scope_key, $6, NULL))) END,
                   changed_at = CASE WHEN value IS DISTINCT FROM $8 OR owner IS DISTINCT FROM $7 THEN now() ELSE changed_at END
             WHERE environment = $1 AND site = $2 AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key = $5 AND xmin::text = $11 AND expires_at > clock_timestamp()
               AND (viewers IS NULL OR NOT {MissingVisit})
        """ + AnnounceWrite);

    private static readonly Statement RemoveValue = new($"""
        WITH gone AS (
            DELETE FROM portaqor.shared_state AS s
             WHERE environment = $1 AND site = $2 AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key = $6 AND xmin::text = $7 AND expires_at > clock_timestamp()
               AND (viewers IS NULL OR NOT {MissingVisit})
         RETURNING audience
        ), told AS (
        """ + AnnounceRemoval + """
        )
        SELECT 1 FROM gone
        """);

    /// <summary>One hint per distinct audience. A server-only registration has no topic.</summary>
    private const string AnnounceRemoval = """

        INSERT INTO portaqor.event (environment, site, topic, kind, subject, state_audience)
        SELECT DISTINCT $1, $2, CASE WHEN audience IS NULL THEN $5 ELSE $1 || '/' || $2 || '/audience/' || $4 END,
               CASE WHEN audience IS NULL THEN 'state' ELSE 'private-state' END, $3, audience FROM gone WHERE $5 IS NOT NULL

        """;

    // The logical address index is the arbiter of ON CONFLICT. Two simultaneous first inserts with the same physical
    // address could otherwise collide in the primary key before PostgreSQL resolves the logical conflict.
    private const string EntryLock = "SELECT pg_advisory_xact_lock(hashtextextended('entry/' || $1::text || '/' || $2::text || '/' || $3::text || '/' || $4::text, 0))";

    private static void LockEntry(UnitOfWork work, OpenState state, string entry) =>
        work.Add(WorkPhase.Limit, EntryLock, [Parameters.Text(state.Environment), Parameters.Text(state.Definition.Name), Parameters.Text(state.Scope), Parameters.Text(entry)]);

    /// <summary>Additions to one list follow each other. Only a new statement sees what the previous one has stored.</summary>
    private const string AppendLock = "SELECT pg_advisory_xact_lock(hashtextextended('state/' || $1::text || '/' || $2::text || '/' || $3::text, 0))";

    /// <summary>
    /// The name of an entry is a number that only grows, and the ID of the addition, so that a repeated statement finds what it has stored already. The number is the
    /// time, or one more than the last number when a clock has gone back. All sites get the same name.
    /// </summary>
    private static readonly Statement Append = new("""
        WITH known AS (
            SELECT site, entry_key, expires_at FROM portaqor.shared_state
             WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND ltrim(scope_key, '!') = $4 AND coalesce(appended, entry_key ~ '^[0-9]{16}-[0-9a-f]{32}$')
        ), next AS (
            SELECT lpad(greatest((extract(epoch FROM clock_timestamp()) * 1000000)::bigint, max(left(entry_key, 16)::bigint) + 1)::text, 16, '0') || '-' || $5 AS entry_key
              FROM known HAVING count(*) FILTER (WHERE right(entry_key, 32) = $5) = 0
        ), added AS (
            INSERT INTO portaqor.shared_state (environment, site, name, scope_key, entry_key, contact_id, owner, value, expires_at, appended, viewers)
            SELECT $1, target.site, $3, CASE WHEN $12 THEN '!' || $4 ELSE $4 END, next.entry_key, $6, $7, $8, clock_timestamp() + $9, true,
                   CASE WHEN $12 THEN portaqor.state_viewers($1, target.site, $4, $6, NULL) END FROM next, unnest($2::text[]) AS target (site)
         RETURNING site
        ), told AS (
            INSERT INTO portaqor.event (environment, site, topic, kind, subject, contact_id)
            SELECT $1, target.site, target.topic, 'state', $3, $6 FROM added JOIN unnest($2::text[], $10::text[]) AS target (site, topic) USING (site) WHERE target.topic <> ''
        ), placed AS (
            SELECT site, entry_key, row_number() OVER (PARTITION BY site ORDER BY expires_at > clock_timestamp() DESC, entry_key DESC) AS place FROM known
        )
        DELETE FROM portaqor.shared_state old USING placed, added
         WHERE old.environment = $1 AND old.name = $3 AND ltrim(old.scope_key, '!') = $4 AND old.site = placed.site AND old.entry_key = placed.entry_key
           AND added.site = placed.site AND placed.place >= $11 AND coalesce(old.appended, true)
        """);

    /// <summary>For a system that works for several sites: all of them or none.</summary>
    private static readonly Statement HoldsAll = new("""
        SELECT portaqor.require((
            SELECT count(*) FROM portaqor.shared_state
             WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key = $5 AND owner = $6 AND audience IS NULL) = $7, 'PQ004')
        """);

    // A conflicting DELETE can leave INSERT with a timestamp calculated before the wait. An earlier site may
    // also have waited on a later one. Repair those leases in the same batch, without rewriting normal heartbeats.
    private static readonly Statement RenewAfterWait = new("""
        UPDATE portaqor.shared_state SET expires_at = clock_timestamp() + $7
         WHERE environment = $1 AND site = ANY ($2) AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key = $5 AND owner = $6 AND audience IS NOT DISTINCT FROM $8
           AND expires_at < clock_timestamp() + $7 - interval '10 milliseconds'
        """);

    private static readonly Statement Remove = new("""
        WITH gone AS (
            DELETE FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key = $6
         RETURNING audience
        )
        """ + AnnounceRemoval);

    /// <summary>One event for all entries, and none without an entry. Locked in one order, so two of them cannot wait for each other.</summary>
    private static readonly Statement Clear = new("""
        WITH entries AS (
            SELECT entry_key FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND ltrim(scope_key, '!') = $4
             ORDER BY entry_key FOR UPDATE
        ), gone AS (
            DELETE FROM portaqor.shared_state
             WHERE environment = $1 AND site = $2 AND name = $3 AND ltrim(scope_key, '!') = $4 AND entry_key IN (SELECT entry_key FROM entries)
         RETURNING audience
        )
        """ + AnnounceRemoval);

    public async Task<IReadOnlyDictionary<string, TValue>> GetAsync<TValue>(string name, ScopeKey key, CancellationToken cancellationToken) where TValue : class
    {
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var entries = new Dictionary<string, TValue>(StringComparer.Ordinal);
        List<(string Site, string Entry, TValue Value)>? found = state.Sites.Count > 1 ? [] : null;
        var audience = await ReadAccessAsync(state.Definition, cancellationToken);
        try
        {
            using var measurement = call.Timings.Measure(CallPart.Database);
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(state.Sql(Read), connection)
            {
                Parameters = { Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(name), Parameters.Text(state.Scope) },
            };
            command.Parameters.AddRange(audience);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var value = JsonSerializer.Deserialize<TValue>(reader.GetFieldValue<byte[]>(2), PortaqorJson.Plain)!;
                if (found is null) entries.Add(reader.GetString(1), value);
                else found.Add((reader.GetString(0), reader.GetString(1), value));
            }
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }

        // The same entry can exist on several sites of a system. The first site counts.
        if (found is null) return entries;
        foreach (var site in state.Sites)
        {
            foreach (var entry in found.Where(entry => entry.Site == site.Name)) entries.TryAdd(entry.Entry, entry.Value);
        }

        return entries;
    }

    private async Task<NpgsqlParameter[]> ReadAccessAsync(StateDefinition definition, CancellationToken cancellationToken)
    {
        var roles = await scopes.RolesAsync(definition.Scope, cancellationToken);
        return
        [
            new NpgsqlParameter<bool> { TypedValue = call.Originator.Kind is OriginatorKind.System or OriginatorKind.Schedule },
            Parameters.Id(call.Originator.ContactId), Parameters.Texts(definition.Options.AllowRoleAudience ? [.. roles] : []),
            new NpgsqlParameter<bool> { TypedValue = definition.Options.RequireAudience },
        ];
    }

    public Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class =>
        StoreAsync(name, key, entry, value, null, cancellationToken);

    public Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, LiveAudience audience, CancellationToken cancellationToken) where TValue : class =>
        StoreAsync(name, key, entry, value, audience ?? throw new ArgumentNullException(nameof(audience)), cancellationToken);

    public Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, StateWriteOptions options, CancellationToken cancellationToken) where TValue : class =>
        StoreAsync(name, key, entry, value, options.Audience, cancellationToken, options.ExpiresAfter);

    private async Task StoreAsync<TValue>(string name, ScopeKey key, string entry, TValue value, LiveAudience? audience, CancellationToken cancellationToken, TimeSpan? expiresAfter = null) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var content = Content(state, entry, value);
        if (expiresAfter is { } lifetime)
            state = state with { Definition = WithLifetime(state.Definition, lifetime) };
        var recipients = Recipients(call, state.Definition, audience).Json;
        await call.SaveAsync("change of shared state", work =>
        {
            LockEntry(work, state, entry);
            foreach (var site in state.InLockOrder) work.Add(WorkPhase.Write, state.Sql(Set), Values(state, site, entry, content, recipients));
            FinishWrite(work, state, entry, recipients);
            if (state.Announces) work.Ring(Hints.Event);
        }, cancellationToken);
    }

    public async Task<bool> TrySetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        var content = Content(state, entry, value);
        CheckUnaddressed(state.Definition);
        var isHeld = false;
        // Not in the unit of work of the handler: the answer is needed now, and it must not hold the row until the handler has ended.
        var work = units.Begin(call.Lease);
        LockEntry(work, state, entry);
        // The same owner can set it twice.
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        foreach (var site in state.InLockOrder)
            work.Add(WorkPhase.Write, state.Sql(TrySet), Values(state, site, entry, content), async (reader, token) => isHeld = await reader.ReadAsync(token));
        if (state.Sites.Count > 1)
        {
            work.Add(WorkPhase.Write, state.Sql(HoldsAll),
            [
                Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(name), Parameters.Text(state.Scope),
                Parameters.Text(entry), Parameters.Text(OriginatorText.Of(call)), Parameters.Number((long)state.Sites.Count),
            ]);
        }

        FinishWrite(work, state, entry);
        if (state.Announces) work.Ring(Hints.Event);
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

    private void FinishWrite(UnitOfWork work, OpenState state, string entry, byte[]? audience = null) =>
        work.Add(WorkPhase.Write, state.Sql(RenewAfterWait),
        [
            Parameters.Text(state.Environment), Parameters.Texts([.. state.Sites.Select(site => site.Name)]), Parameters.Text(state.Definition.Name),
            Parameters.Text(state.Scope), Parameters.Text(entry), Parameters.Text(OriginatorText.Of(call)), Parameters.Time(state.Definition.ExpiresAfter), Parameters.Json(audience),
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
                work.Add(WorkPhase.Write, state.Sql(Remove),
                [
                    Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(name), Parameters.Text(state.Scope), Parameters.Text(state.TopicOf(site)),
                    Parameters.Text(entry),
                ]);
            }

            if (state.Announces) work.Ring(Hints.Event);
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
                work.Add(WorkPhase.Write, state.Sql(Clear),
                [
                    Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(name), Parameters.Text(state.Scope), Parameters.Text(state.TopicOf(site)),
                ]);
            }

            if (state.Announces) work.Ring(Hints.Event);
        }, cancellationToken);
    }

    public async Task AppendAsync<TValue>(string name, ScopeKey key, TValue value, int keep, CancellationToken cancellationToken) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        ArgumentNullException.ThrowIfNull(value);
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        CheckKept(state.Definition, keep);
        var content = Limited(state, value);
        var id = Guid.NewGuid().ToString("N");
        SiteRuntime[] sites = [.. state.InLockOrder];
        await call.SaveAsync("change of shared state", work =>
        {
            work.Add(WorkPhase.Limit, AppendLock, [Parameters.Text(state.Environment), Parameters.Text(name), Parameters.Text(state.Scope)]);
            work.Add(WorkPhase.Write, state.Sql(Append),
            [
                Parameters.Text(state.Environment), Parameters.Texts([.. sites.Select(site => site.Name)]), Parameters.Text(name), Parameters.Text(state.Scope), Parameters.Text(id),
                Parameters.Id(call.Originator.ContactId), Parameters.Text(OriginatorText.Of(call)), Parameters.Json(content), Parameters.Time(state.Definition.ExpiresAfter),
                Parameters.Texts([.. sites.Select(site => state.TopicOf(site) ?? "")]), Parameters.Number((long)keep), new NpgsqlParameter<bool> { TypedValue = state.Definition.EndsWithPresence },
            ]);
            if (state.Announces) work.Ring(Hints.Event);
        }, cancellationToken);
    }

    public async Task<TValue?> UpdateAsync<TValue>(string name, ScopeKey key, string entry, Func<TValue?, TValue?> change, CancellationToken cancellationToken) where TValue : class
    {
        call.Effects.ThrowIfReadOnly("change of shared state");
        ArgumentNullException.ThrowIfNull(change);
        var state = await OpenAsync(name, key, typeof(TValue), cancellationToken);
        CheckEntry(entry);
        // A system can work for several sites, whose entries differ. Each is changed from its own value.
        var results = new List<(SiteRuntime Site, TValue? Value)>();
        foreach (var site in state.InLockOrder) results.Add((site, await UpdateAsync(state, site, entry, change, cancellationToken)));
        return results.Single(result => result.Site == state.Sites[0]).Value;
    }

    /// <summary>Whoever loses calculates again from the new value. Each round has a winner, so everybody comes to an end.</summary>
    private async Task<TValue?> UpdateAsync<TValue>(OpenState state, SiteRuntime site, string entry, Func<TValue?, TValue?> change, CancellationToken cancellationToken) where TValue : class
    {
        var backoff = 10;
        while (true)
        {
            await call.Gate.PassAsync(cancellationToken);
            var old = await FindAsync(state, site, entry, cancellationToken);
            var next = change(old is null ? null : JsonSerializer.Deserialize<TValue>(old.Payload, PortaqorJson.Plain));
            if (old is null && next is null) return null;
            if (await ReplaceAsync(state, site, entry, old, next is null ? null : Limited(state, next), cancellationToken)) return next;
            await Task.Delay(Random.Shared.Next(1, backoff), cancellationToken);
            backoff = Math.Min(160, backoff * 2);
        }
    }

    private sealed record Previous(byte[] Payload, string Version);

    private async Task<Previous?> FindAsync(OpenState state, SiteRuntime site, string entry, CancellationToken cancellationToken)
    {
        var audience = await ReadAccessAsync(state.Definition, cancellationToken);
        try
        {
            using var measurement = call.Timings.Measure(CallPart.Database);
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(state.Sql(Find), connection)
            {
                Parameters =
                {
                    Parameters.Text(state.Environment), Parameters.Texts([site.Name]), Parameters.Text(state.Definition.Name), Parameters.Text(state.Scope),
                },
            };
            command.Parameters.AddRange(audience);
            command.Parameters.Add(Parameters.Text(entry));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            if (reader.IsDBNull(0)) throw new PortaqorException(ErrorCode.Denied, "This contact cannot update the entry.");
            return new Previous(reader.GetFieldValue<byte[]>(0), reader.GetString(1));
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }

    /// <summary>False when the entry has another value by now. A lost answer stays unknown: sent again, the change could count twice.</summary>
    private async Task<bool> ReplaceAsync(OpenState state, SiteRuntime site, string entry, Previous? old, byte[]? next, CancellationToken cancellationToken)
    {
        var isStored = false;
        var work = units.Begin(call.Lease);
        Func<System.Data.Common.DbDataReader, CancellationToken, Task> read = async (reader, token) => isStored = await reader.ReadAsync(token);
        if (next is null)
        {
            work.Add(WorkPhase.Write, state.Sql(RemoveValue),
            [
                Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(state.Definition.Name), Parameters.Text(state.Scope), Parameters.Text(state.TopicOf(site)),
                Parameters.Text(entry), Parameters.Text(old!.Version),
            ], read);
        }
        else if (old is null)
        {
            CheckUnaddressed(state.Definition);
            LockEntry(work, state, entry);
            work.Add(WorkPhase.Write, state.Sql(AddOnly), Values(state, site, entry, next), read);
            FinishWrite(work, state, entry);
        }
        else work.Add(WorkPhase.Write, state.Sql(Replace), [.. BasicValues(state, site, entry, next), Parameters.Text(old.Version)], read);

        if (state.Announces) work.Ring(Hints.Event);
        await call.CommitAsync(work, cancellationToken);
        return isStored;
    }

    /// <summary>Finds the registration and asks its rule.</summary>
    private async Task<OpenState> OpenAsync(string name, ScopeKey key, Type? type, CancellationToken cancellationToken)
    {
        var definition = registrations.States.GetValueOrDefault(name) ?? throw new InvalidOperationException($"The state '{name}' is not registered.");
        if (type is not null && type != definition.Content.Type)
            throw new InvalidOperationException($"The state '{name}' is registered with {definition.Content.Type.Name}, not {type.Name}.");
        if (definition.Scope is null)
        {
            await call.Gate.PassAsync(cancellationToken);
            return new OpenState(definition, key, call.Sites);
        }

        CallScopes.CheckKey(definition.Scope, key);
        var sites = scopes.Sites(definition.Scope);
        await scopes.AllowAsync(definition.Scope, key, cancellationToken);
        return new OpenState(definition, key, definition.Scope.SharedWith.Count > 0 ? [HomeOf(definition.Scope, sites[0].Environment)] : sites);
    }

    internal static StateDefinition WithLifetime(StateDefinition definition, TimeSpan lifetime)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lifetime, definition.ExpiresAfter);
        return definition with { Options = definition.Options with { ExpiresAfter = lifetime } };
    }

    internal static void CheckUnaddressed(StateDefinition definition)
    {
        if (definition.Options.RequireAudience) throw new InvalidOperationException($"State '{definition.Name}' requires an explicit audience.");
    }

    internal static (LiveAudience? Audience, byte[]? Json) Recipients(CallState call, StateDefinition definition, LiveAudience? audience)
    {
        if (audience is null)
        {
            CheckUnaddressed(definition);
            return default;
        }

        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot target an audience.");
        if (definition.Scope is { SharedWith.Count: > 0 }) throw new InvalidOperationException("A state audience needs a site-local scope.");
        if (definition.EndsWithPresence && audience.Roles.Count != 0) throw new InvalidOperationException("EndsWithPresence needs individually named contacts.");
        if (!definition.Options.AllowRoleAudience && audience.Roles.Count != 0) throw new InvalidOperationException($"State '{definition.Name}' does not allow web roles.");
        if (definition.Options.IncludeAuthor && call.Originator.ContactId is { } author && !audience.Contacts.Contains(author))
            audience = new LiveAudience(audience.Roles, [.. audience.Contacts, author]);
        return (audience, EventPublisher.Limited(AudienceMessage.Write(audience, "{}"u8.ToArray()), definition.Name));
    }

    private List<NpgsqlParameter> Values(OpenState state, SiteRuntime site, string entry, byte[] content, byte[]? audience = null) =>
    [
        .. BasicValues(state, site, entry, content), Parameters.Json(audience), new NpgsqlParameter<bool> { TypedValue = state.Definition.EndsWithPresence },
    ];

    private List<NpgsqlParameter> BasicValues(OpenState state, SiteRuntime site, string entry, byte[] content) =>
    [
        Parameters.Text(state.Environment), Parameters.Text(site.Name), Parameters.Text(state.Definition.Name), Parameters.Text(state.Scope), Parameters.Text(entry),
        Parameters.Id(call.Originator.ContactId), Parameters.Text(OriginatorText.Of(call)), Parameters.Json(content), Parameters.Time(state.Definition.ExpiresAfter),
        Parameters.Text(state.TopicOf(site)),
    ];

    private static byte[] Content(OpenState state, string entry, object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        CheckEntry(entry);
        return Limited(state, value);
    }

    public static void CheckKept(StateDefinition definition, int keep)
    {
        CheckUnaddressed(definition);
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keep, definition.Options.MaxKept);
    }

    private static byte[] Limited(OpenState state, object value) => Limited(state.Definition, value);

    internal static byte[] Limited(StateDefinition definition, object value)
    {
        var content = EventPublisher.Limited(definition.Content.Write(value), definition.Name);
        return content.Length <= definition.Options.MaxValueBytes ? content
            : throw new InvalidOperationException($"State '{definition.Name}' allows at most {definition.Options.MaxValueBytes} bytes.");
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
        public string Scope => $"{Definition.Scope?.Name}/{Key.Value}";

        public bool Announces => Definition.Options.AnnounceChanges && Definition.Scope is not null;

        public string? TopicOf(SiteRuntime site) => Announces && Definition.Scope is { } scope ? Topics.Scope(site, scope.SharedWith.Count > 0, scope.Name, Key) : null;

        public string Sql(Statement statement) => Definition.Durable ? statement.Durable : statement.Temporary;
    }
}
