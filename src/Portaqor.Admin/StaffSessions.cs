using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Admin;

/// <summary>A signed-in staff member.</summary>
/// <param name="ObjectId">In Entra ID. The name is never used to recognize somebody.</param>
/// <param name="Name">Only shown to this person.</param>
/// <param name="Role">As Dataverse said it last.</param>
/// <param name="IsConfirmed">Dataverse has confirmed the role within five minutes. Without it nothing can be changed.</param>
internal sealed record StaffSession(Guid ObjectId, string Name, StaffRole Role, bool IsConfirmed)
{
    /// <summary>For columns that say who did something.</summary>
    public string By => $"staff:{ObjectId:D}";
}

/// <summary>
/// Sessions of staff in PostgreSQL, so every instance knows them. The cookie holds 32 random bytes and nothing else, and the database only their
/// hash: neither a copy of the database nor the keys of Data Protection open the page.
/// </summary>
internal sealed class StaffSessions(IDatabase database, StaffRoles roles, PortaqorSettings settings)
{
    /// <summary>The prefix makes browsers refuse it from another host and without <c>Secure</c>.</summary>
    public const string Cookie = "__Host-portaqor-staff";

    private const int KeyBytes = 32;
    private static readonly TimeSpan Confirmed = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Viewing = TimeSpan.FromMinutes(60);
    private static readonly CookieOptions CookieOptions = new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true };
    private readonly Guid _tenantId = Guid.Parse(settings.Admin!.TenantId);

    /// <summary>Starts a session of at most eight hours with a new key and ends the one that this browser had.</summary>
    public async Task BeginAsync(HttpContext http, Guid objectId, string name, StaffRole role, CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        await RunAsync(
            [
                .. HashOf(http) is { } old ? [End(old)] : Array.Empty<NpgsqlBatchCommand>(),
                new("""
                    INSERT INTO portaqor.staff_session (key_hash, tenant_id, object_id, display_name, role, expires_at)
                    VALUES ($1, $2, $3, $4, $5, now() + interval '8 hours')
                    """)
                {
                    Parameters =
                    {
                        Hash(SHA256.HashData(key)),
                        Tenant(),
                        new() { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid },
                        new() { Value = name, NpgsqlDbType = NpgsqlDbType.Text },
                        Role(role),
                    },
                },
            ],
            cancellationToken);
        http.Response.Cookies.Append(Cookie, Base64Url.EncodeToString(key), CookieOptions);
    }

    /// <summary>
    /// The session of this request, or null: no session, an ended one, or a person who lost the role. Throws <see cref="ErrorCode.Unavailable"/>
    /// when the last answer about the role is more than an hour old and there is no new one.
    /// </summary>
    public async Task<StaffSession?> FindAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (HashOf(http) is not { } hash || await ReadAsync(hash, cancellationToken) is not (var session, var age, var checkedAt)) return null;
        if (age <= Confirmed) return session;
        StaffRole? role;
        try
        {
            role = await roles.FindAsync(session.ObjectId, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
        {
            // While waiting, the hour may have passed or another instance may have changed the role.
            if (await ReadAsync(hash, cancellationToken) is not (var current, var currentAge, _) || current.ObjectId != session.ObjectId) return null;
            if (currentAge > Viewing) throw;
            return current with { IsConfirmed = false };
        }

        if (role is null)
        {
            await RunAsync([End(hash)], cancellationToken);
            return null;
        }

        // A sign-out, expiry or another instance's role check can race the Dataverse lookup.
        var renewed = await RunAsync(
            [new("""
                UPDATE portaqor.staff_session SET role = $3, role_checked_at = clock_timestamp()
                 WHERE key_hash = $1 AND tenant_id = $2 AND role_checked_at = $4 AND expires_at > clock_timestamp()
                RETURNING object_id
                """) { Parameters = { Hash(hash), Tenant(), Role(role.Value), new() { Value = checkedAt, NpgsqlDbType = NpgsqlDbType.TimestampTz } } }],
            cancellationToken);
        if (renewed.Count == 1) return session with { Role = role.Value };

        if (await ReadAsync(hash, cancellationToken) is not (var latest, var latestAge, _) || latest.ObjectId != session.ObjectId || latestAge > Confirmed) return null;
        return role is StaffRole.Viewer ? latest with { Role = StaffRole.Viewer } : latest;
    }

    private async Task<(StaffSession Session, TimeSpan Age, DateTime CheckedAt)?> ReadAsync(byte[] hash, CancellationToken cancellationToken)
    {
        var rows = await RunAsync(
            [
                new("""
                    SELECT object_id, display_name, role, role_checked_at, clock_timestamp() - role_checked_at AS role_age
                      FROM portaqor.staff_session WHERE key_hash = $1 AND tenant_id = $2 AND expires_at > clock_timestamp()
                    """) { Parameters = { Hash(hash), Tenant() } },
            ],
            cancellationToken);
        if (rows is not [var row]) return null;
        var session = new StaffSession(row.Id("object_id")!.Value, row.Text("display_name")!, Enum.Parse<StaffRole>(row.Text("role")!, ignoreCase: true), IsConfirmed: true);
        return (session, row.Duration("role_age")!.Value, row.Time("role_checked_at")!.Value);
    }

    /// <summary>Whose session the request shows, without renewing or checking it.</summary>
    public async Task<Guid?> FindOwnerAsync(HttpContext http, CancellationToken cancellationToken) =>
        HashOf(http) is { } hash
        && await RunAsync([new("SELECT object_id FROM portaqor.staff_session WHERE key_hash = $1 AND tenant_id = $2 AND expires_at > now()") { Parameters = { Hash(hash), Tenant() } }], cancellationToken) is [var row]
            ? row.Id("object_id")
            : null;

    /// <summary>Ends the session on every instance.</summary>
    public async Task EndAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (HashOf(http) is { } hash) await RunAsync([End(hash)], cancellationToken);
        http.Response.Cookies.Delete(Cookie, CookieOptions);
    }

    private static byte[]? HashOf(HttpContext http)
    {
        Span<byte> key = stackalloc byte[KeyBytes];
        return http.Request.Cookies[Cookie] is { Length: 43 } text && Base64Url.TryDecodeFromChars(text, key, out var length) && length == KeyBytes
            ? SHA256.HashData(key)
            : null;
    }

    private NpgsqlBatchCommand End(byte[] hash) => new("DELETE FROM portaqor.staff_session WHERE key_hash = $1 AND tenant_id = $2") { Parameters = { Hash(hash), Tenant() } };

    private NpgsqlParameter Tenant() => new() { Value = _tenantId, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Hash(byte[] hash) => new() { Value = hash, NpgsqlDbType = NpgsqlDbType.Bytea };

    private static NpgsqlParameter Role(StaffRole role) => new() { Value = role is StaffRole.Admin ? "admin" : "viewer", NpgsqlDbType = NpgsqlDbType.Text };

    /// <summary>The rows of the first statement.</summary>
    private async Task<IReadOnlyList<AdminRow>> RunAsync(IReadOnlyList<NpgsqlBatchCommand> statements, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection) { Timeout = 10 };
        foreach (var statement in statements) batch.BatchCommands.Add(statement);
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            return await AdminRow.ReadAsync(reader, cancellationToken);
        }
        catch (NpgsqlException exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
        {
            throw translated;
        }
    }
}
