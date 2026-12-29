using Npgsql;
using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.Echo;

internal sealed partial class ConversationStore
{
    private async Task CheckOpenAsync(Guid id, Guid me, Guid[] audience, Dictionary<Guid, Guid> viewers, CancellationToken token)
    {
        if (options is { CanOpen: null, OnChange: null, ResolveAuthors: false }) return;
        var remember = options.CanOpen is null ? TimeSpan.Zero : options.RememberEndFor ?? options.IdleAtMost ?? definition.Idle;
        // A new visit changes a reference, but it does not change the people in the private group.
        Guid[] recipients = options.CanOpen is not null ? [.. audience.Select(person => viewers[person]).Order()] : [];
        if (options.CanOpen is { } allow)
        {
            var previous = remember > TimeSpan.Zero ? await PreviousAsync(recipients, remember, token) : null;
            var address = new ConversationAddress(site.Environment.Name, site.Name, request.Scope, request.Key);
            if (!allow(new ConversationOpening(address, contact, me, Array.AsReadOnly(recipients), previous)))
                throw new PortaqorException(ErrorCode.Denied, "This conversation cannot be opened.");
        }

        if (remember == TimeSpan.Zero && options.OnChange is null && !options.ResolveAuthors) return;
        await using var add = AtKey("""
            WITH forgotten AS (
                DELETE FROM portaqor.conversation_control
                 WHERE (environment, site, scope, scope_key) = ($1, $2, $3, $4) AND recipients = $6 AND ended_at IS NOT NULL
            ), opened AS (
                INSERT INTO portaqor.conversation_control (environment, site, scope, scope_key, id, recipients, observe, authors, remember, retention)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $11)
                RETURNING *
            )
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, viewer, expires_at)
            SELECT environment, site, scope, scope_key, id, 'Opened', $10, clock_timestamp() + retention FROM opened WHERE observe
            """, Parameters.Id(id), Ids(remember == TimeSpan.Zero ? [] : recipients),
            new NpgsqlParameter<bool> { TypedValue = options.OnChange is not null },
            new NpgsqlParameter<bool> { TypedValue = options.ResolveAuthors }, Parameters.Time(remember), Parameters.Id(me), Parameters.Time(options.ChangeRetention));
        await add.ExecuteNonQueryAsync(token);
    }

    private async Task<ConversationClosure?> PreviousAsync(Guid[] recipients, TimeSpan remember, CancellationToken token)
    {
        await using var find = AtKey($"""
            SELECT id, reason, ended_at, ended_by, contact_id FROM portaqor.conversation_control
             WHERE {Here} AND recipients = $5 AND ended_at IS NOT NULL AND forget_at > statement_timestamp()
               AND ended_at + $6 > statement_timestamp()
             ORDER BY ended_at DESC LIMIT 1
            """, Ids(recipients), Parameters.Time(remember));
        await using var row = await find.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return null;
        return new ConversationClosure(row.GetGuid(0), Enum.Parse<ConversationChangeKind>(row.GetString(1)),
            row.GetFieldValue<DateTimeOffset>(2), row.IsDBNull(3) ? null : row.GetGuid(3), row.IsDBNull(4) ? null : row.GetGuid(4));
    }

    private async Task EndingAsync(Guid id, Guid me, CancellationToken token)
    {
        await using var end = AtKey($"""
            UPDATE portaqor.conversation_control SET reason = 'Ended', ended_by = $5, contact_id = $6
             WHERE {Here} AND id = $7
            """, Parameters.Id(me), Parameters.Id(contact), Parameters.Id(id));
        await end.ExecuteNonQueryAsync(token);
    }
}

internal sealed class ConversationControl(CallState call, CallScopes scopes, IDatabase database) : IConversationControl
{
    private const string Match = "(environment, site, scope, scope_key) = ($1, $2, $3, $4) AND ($5::uuid IS NULL OR id = $5)";

    public async Task EndAsync(string scope, ScopeKey key, Guid? id, CancellationToken cancellationToken)
    {
        var options = await CheckAsync(scope, key, cancellationToken);
        if (!options.AllowServerEnd) throw new PortaqorException(ErrorCode.Denied, "Server ends are disabled.");
        await call.SaveAsync("conversation end", work =>
        {
            // Lock in the same order as a page end. Keep the end and any hook in the handler's transaction.
            work.Add(WorkPhase.Write, "SELECT pg_advisory_xact_lock(hashtextextended('conversation/' || $1 || '/' || $2 || '/' || $3 || '/' || $4, 0))",
                [Parameters.Text(call.Site.Environment.Name), Parameters.Text(call.Site.Name), Parameters.Text(scope), Parameters.Text(key.Value)]);
            work.Add(WorkPhase.Write, $"""
                UPDATE portaqor.conversation_control w SET reason = 'Server'
                 WHERE (w.environment, w.site, w.id) IN (
                    SELECT environment, site, id FROM portaqor.conversation WHERE {Match} ORDER BY id FOR UPDATE)
                """, At(scope, key, id));
            work.Add(WorkPhase.Write, $"DELETE FROM portaqor.conversation WHERE {Match}", At(scope, key, id));
        }, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> AuthorsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken)
    {
        var options = await CheckAsync(scope, key, cancellationToken);
        if (!options.ResolveAuthors) throw new PortaqorException(ErrorCode.Denied, "Author resolution is disabled.");
        return await ResolveAsync(scope, key, id, Authors, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> ParticipantsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken)
    {
        var options = await CheckAsync(scope, key, cancellationToken);
        if (!options.ResolveParticipants) throw new PortaqorException(ErrorCode.Denied, "Participant resolution is disabled.");
        return await ResolveAsync(scope, key, id, Participants, cancellationToken);
    }

    private const string ActiveRoom = $"""

             WHERE {Match} AND c.expires_at > statement_timestamp()
               AND portaqor.conversation_active(c.participants, ARRAY(
                    SELECT p.viewer_id FROM portaqor.live_presence p
                     WHERE (p.environment, p.site, p.scope, p.scope_key) = ($1,$2,$3,$4)
                       AND p.expires_at > statement_timestamp()), c.min_participants)
            """;

    private const string Authors = "SELECT a.viewer_id, a.contact_id FROM portaqor.conversation c JOIN portaqor.conversation_author a USING (environment, site, id)" + ActiveRoom;
    private const string Participants = "SELECT a.viewer_id, a.contact_id FROM portaqor.conversation c JOIN portaqor.conversation_participant a USING (environment, site, id)" + ActiveRoom;

    private async Task<IReadOnlyDictionary<Guid, Guid>> ResolveAsync(string scope, ScopeKey key, Guid id, string query, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddRange(At(scope, key, id));
        var people = new Dictionary<Guid, Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) people.Add(reader.GetGuid(0), reader.GetGuid(1));
        return people;
    }

    private NpgsqlParameter[] At(string scope, ScopeKey key, Guid? id) =>
        [Parameters.Text(call.Site.Environment.Name), Parameters.Text(call.Site.Name), Parameters.Text(scope), Parameters.Text(key.Value), Parameters.Id(id)];

    private async Task<ConversationOptions> CheckAsync(string name, ScopeKey key, CancellationToken token)
    {
        var scope = scopes.Find(name);
        CallScopes.CheckKey(scope, key);
        if (!scope.IsOn(call.Site) || scope.Conversation is not { } definition)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        await scopes.AllowAsync(scope, key, token);
        var options = definition.Choose is { } choose
            ? choose(new ConversationAddress(call.Site.Environment.Name, call.Site.Name, name, key.Value)) : definition.Options;
        if (options is null || options.Problem(definition.Keep, definition.Idle) is not null)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        return options;
    }
}
