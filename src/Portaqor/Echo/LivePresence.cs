using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>Reads short leases on the primary site of a call. Even a shared scope has a separate audience on each site.</summary>
internal sealed class LivePresence(CallState call, CallScopes scopes, IAccessControl access, IDatabase database, IDataProtectionProvider protection, CallerReader callers) : ILivePresence
{
    private const string Filter = """
        FROM portaqor.live_presence
         WHERE environment = $1 AND site = $2 AND scope = $3 AND expires_at > now()
        """;

    public async Task<int> CountAsync(string scope, ScopeKey key, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        CallScopes.CheckKey(definition, key);
        await scopes.AllowAsync(definition, key, cancellationToken);
        var counts = await ReadAsync(scope, $"SELECT count(DISTINCT contact_id)::int {Filter} AND scope_key = $4",
            reader => reader.GetInt32(0), cancellationToken, Parameters.Text(key.Value));
        return counts.Single();
    }

    public async Task<Page<Guid>> ViewersAsync(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        if (definition.Presence != PresenceMode.Viewers) throw new InvalidOperationException($"The scope '{scope}' does not expose viewer IDs.");
        CallScopes.CheckKey(definition, key);
        await scopes.AllowAsync(definition, key, cancellationToken);
        var cursor = Cursor(scope, key.Value, page);
        var after = Position(cursor, page) is { } position ? Guid.Parse(position) : (Guid?)null;
        var viewers = await ReadAsync(scope, $"""
            SELECT DISTINCT contact_id {Filter} AND scope_key = $4 AND (contact_id > $5 OR $5 IS NULL) ORDER BY contact_id LIMIT $6
            """, reader => reader.GetGuid(0), cancellationToken, Parameters.Text(key.Value), Parameters.Id(after), Parameters.Number(page.Size + 1));
        string? next = null;
        if (viewers.Count > page.Size)
        {
            viewers.RemoveAt(page.Size);
            next = cursor.Protect(viewers[^1].ToString("D"));
        }

        return new Page<Guid>(viewers, next);
    }

    public async Task<Page<PresentContact<TDetails>>> ViewersAsync<TDetails>(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken) where TDetails : class
    {
        var definition = Find(scope);
        var contract = DetailsOf<TDetails>(definition);
        CallScopes.CheckKey(definition, key);
        await scopes.AllowAsync(definition, key, cancellationToken);
        var cursor = Cursor(scope, key.Value, page);
        var after = Position(cursor, page) is { } position ? Guid.Parse(position) : (Guid?)null;
        // The oldest lease has the time of the arrival. An instance of an older version gives its own leases a new one.
        var viewers = await ReadAsync(scope, $"""
            SELECT v.contact_id, v.since, (
                SELECT d.details FROM portaqor.live_presence_detail d
                 WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id) = ($1, $2, $3, $4, v.contact_id) AND d.expires_at > now()
                 ORDER BY d.set_at DESC, d.page_id DESC LIMIT 1), v.viewer_id
              FROM (SELECT DISTINCT ON (contact_id) contact_id, since, viewer_id {Filter} AND scope_key = $4 AND (contact_id > $5 OR $5 IS NULL) ORDER BY contact_id, since, viewer_id LIMIT $6) v
             ORDER BY v.contact_id
            """, reader => new PresentContact<TDetails>(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.IsDBNull(2) ? null : Read(reader.GetFieldValue<byte[]>(2))) { Ref = reader.GetGuid(3) },
            cancellationToken, Parameters.Text(key.Value), Parameters.Id(after), Parameters.Number(page.Size + 1));
        string? next = null;
        if (viewers.Count > page.Size)
        {
            viewers.RemoveAt(page.Size);
            next = cursor.Protect(viewers[^1].ContactId.ToString("D"));
        }

        // Filter and page first. A disabled scope, an empty page and the continuation row need no role lookup.
        if (definition.ViewerRoles.Count > 0 && viewers.Count > 0)
        {
            var age = scopes.AgeOf(definition);
            if (definition.ViewerRoleAge < age) age = definition.ViewerRoleAge;
            using var measurement = call.Timings.Measure(CallPart.Authorization);
            var roles = await callers.ViewerRolesAsync(call, [.. viewers.Select(viewer => viewer.ContactId)], definition.ViewerRoles, age, cancellationToken);
            for (var i = 0; i < viewers.Count; i++) viewers[i] = viewers[i] with { Roles = roles[i] };
            await call.Gate.PassAsync(cancellationToken);
        }

        return new Page<PresentContact<TDetails>>(viewers, next);

        // While an update of the host is rolled out, a page can have set what the other version declares.
        TDetails? Read(byte[] json)
        {
            try { return (TDetails)contract.ReadLenient(json, call.Services); }
            catch (PortaqorException) { return null; }
        }
    }

    public async Task<LiveAudience> AudienceAsync(string scope, ScopeKey key, IReadOnlyCollection<Guid> references, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        if (definition.Presence != PresenceMode.Viewers) throw new InvalidOperationException($"The scope '{scope}' does not expose viewer IDs.");
        CallScopes.CheckKey(definition, key);
        await scopes.AllowAsync(definition, key, cancellationToken);
        var ids = CheckReferences(references);
        var contacts = await ReadAsync(scope, $"SELECT DISTINCT contact_id {Filter} AND scope_key = $4 AND viewer_id = ANY ($5)",
            reader => reader.GetGuid(0), cancellationToken, Parameters.Text(key.Value), new NpgsqlParameter<Guid[]> { TypedValue = ids });
        return AudienceOf(ids, contacts);
    }

    public static Guid[] CheckReferences(IReadOnlyCollection<Guid> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count is < 1 or > 256) throw new PortaqorException(ErrorCode.Invalid, "Supply 1 to 256 viewer references.");
        return [.. references.Distinct()];
    }

    public static LiveAudience AudienceOf(Guid[] references, IReadOnlyCollection<Guid> contacts) => references.Length == contacts.Count
        ? new LiveAudience(contacts: contacts) : throw new PortaqorException(ErrorCode.Conflict, "A viewer is missing.");

    /// <summary>The declaration of the details, when it has this type.</summary>
    public static InputContract DetailsOf<TDetails>(ScopeDefinition scope)
    {
        if (scope.Details is not { } contract) throw new InvalidOperationException($"The scope '{scope.Name}' has no Details.");
        return contract.Type == typeof(TDetails) ? contract
            : throw new InvalidOperationException($"The details of the scope '{scope.Name}' are registered with {contract.Type.Name}, not {typeof(TDetails).Name}.");
    }

    public async Task<Page<ActiveScope>> ActiveAsync(string scope, PageRequest page, CancellationToken cancellationToken)
    {
        var definition = Find(scope);
        var cursor = Cursor(scope, "", page);
        var found = await ReadAsync(scope, $"""
            SELECT scope_key, count(DISTINCT contact_id)::int {Filter} AND scope_key > $4 GROUP BY scope_key ORDER BY scope_key LIMIT $5
            """, reader => new ActiveScope(reader.GetString(0), reader.GetInt32(1)), cancellationToken,
            Parameters.Text(Position(cursor, page) ?? ""), Parameters.Number(page.Size + 1));

        // Bound the permission work even if the caller cannot see a single key. The continuation must not reveal the last skipped key.
        string? next = null;
        if (found.Count > page.Size)
        {
            found.RemoveAt(page.Size);
            next = cursor.Protect(found[^1].Key);
        }

        if (found.Count > 0 && call.Originator.Kind == OriginatorKind.Contact)
        {
            var answers = await access.DecideScopesAsync(call, [.. found.Select(row => (definition, new ScopeKey(row.Key)))], TimeSpan.Zero, null, cancellationToken);
            if (answers.Contains(ScopeAnswer.Unknown)) throw new PortaqorException(ErrorCode.Unavailable, "Presence permissions could not be checked.");
            found = [.. found.Where((_, index) => answers[index] == ScopeAnswer.Allowed)];
        }

        await call.Gate.PassAsync(cancellationToken);
        return new Page<ActiveScope>(found, next);
    }

    private ScopeDefinition Find(string name)
    {
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot read presence.");
        var definition = scopes.Find(name);
        if (!definition.IsOn(call.Site)) throw new PortaqorException(ErrorCode.Denied, "The scope is not available on this site.");
        if (definition.Presence == PresenceMode.Off) throw new InvalidOperationException($"The scope '{name}' does not track presence.");
        return definition;
    }

    private IDataProtector Cursor(string scope, string key, PageRequest page)
    {
        if (page.Size is < 1 or > 100) throw new PortaqorException(ErrorCode.Invalid, "A presence page has 1 to 100 entries.");
        return protection.CreateProtector("Portaqor.Presence.v1", call.Site.Environment.Name, call.Site.Name, OriginatorText.Of(call), call.Name,
            scope, key, page.Size.ToString(CultureInfo.InvariantCulture));
    }

    private static string? Position(IDataProtector cursor, PageRequest page)
    {
        if (page.Token is null) return null;
        if (page.Token.Length <= 1024)
        {
            try
            {
                return cursor.Unprotect(page.Token);
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException)
            {
                // All invalid continuations have the same answer.
            }
        }

        throw new PortaqorException(ErrorCode.Invalid, "Invalid presence page token.");
    }

    private async Task<List<T>> ReadAsync<T>(string scope, string sql, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken, params NpgsqlParameter[] values)
    {
        await call.Gate.PassAsync(cancellationToken);
        var rows = new List<T>();
        try
        {
            using var measurement = call.Timings.Measure(CallPart.Database);
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection)
            {
                Parameters = { Parameters.Text(call.Site.Environment.Name), Parameters.Text(call.Site.Name), Parameters.Text(scope) },
            };
            command.Parameters.AddRange(values);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) rows.Add(read(reader));
        }
        catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }

        await call.Gate.PassAsync(cancellationToken);
        return rows;
    }
}
