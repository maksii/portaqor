using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;
using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Admin;

/// <summary>A signed-in staff member.</summary>
/// <param name="ObjectId">In Entra ID. The name is never used to recognize somebody.</param>
/// <param name="Name">Shown to this person, and to administrators in the list of sessions.</param>
/// <param name="Role">As Dataverse said it last.</param>
/// <param name="IsConfirmed">Dataverse has confirmed the role within the current cache window, and for a change just now. Without it only a <see cref="StaffAction.IsStop"/> is possible.</param>
internal sealed record StaffSession(Guid ObjectId, string Name, StaffRole Role, bool IsConfirmed)
{
    /// <summary>Only for a change: the person had a session and has no role any more. The session is ended, and the attempt is audited.</summary>
    public bool IsRevoked { get; init; }

    /// <summary>How long ago Dataverse confirmed the role. At most an hour.</summary>
    public TimeSpan RoleAge { get; init; }

    /// <summary>For columns that say who did something.</summary>
    public string By => $"staff:{ObjectId:D}";
}

/// <summary>What a request with a session is for.</summary>
internal enum StaffUse
{
    /// <summary>The overview refreshes itself. It says nothing about the person being there.</summary>
    Refresh,

    Look,

    /// <summary>Dataverse is asked for the role, however short ago it was asked before.</summary>
    Change,
}

/// <summary>
/// Sessions of staff in PostgreSQL, so every instance knows them. The cookie holds 32 random bytes and nothing else, and the database only their
/// hash: neither a copy of the database nor the keys of Data Protection open the page.
/// </summary>
internal sealed class StaffSessions(IDatabase database, StaffRoles roles, PortaqorSettings settings)
{
    /// <summary>The prefix makes browsers refuse it from another host and without <c>Secure</c>.</summary>
    public const string Cookie = "__Host-portaqor-staff";

    /// <summary>From the sign-in to the end, however much a person does.</summary>
    private readonly TimeSpan _lifetime = settings.Admin!.SessionLifetime;

    private const int KeyBytes = 32;
    private readonly TimeSpan _confirmed = settings.Admin!.RoleCache;
    private readonly TimeSpan _viewing = settings.Admin!.OfflineRoleAge;
    private static readonly CookieOptions CookieOptions = new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true };

    /// <summary>A session that still counts. $1 and $2 as in <see cref="Hash"/> and <see cref="Tenant"/>, $3 the idle timeout and $4 the lifetime.</summary>
    private const string IsAlive = "key_hash = $1 AND tenant_id = $2 AND expires_at > clock_timestamp() AND seen_at > clock_timestamp() - $3 AND created_at > clock_timestamp() - $4";

    private readonly Guid _tenantId = Guid.Parse(settings.Admin!.TenantId);
    private readonly TimeSpan _idle = settings.Admin!.IdleTimeout;

    /// <summary>Starts a session of at most eight hours with a new key and ends the one that this browser had.</summary>
    public async Task BeginAsync(HttpContext http, Guid objectId, string name, StaffRole role, CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        await RunAsync(
            [
                .. HashOf(http) is { } old ? [End(old)] : Array.Empty<NpgsqlBatchCommand>(),
                // Dataverse has just told the role of the person, which counts in their other browsers too.
                new("UPDATE portaqor.staff_session SET role = $3, role_checked_at = clock_timestamp() WHERE object_id = $1 AND tenant_id = $2")
                {
                    Parameters = { new() { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid }, Tenant(), Role(role) },
                },
                new("""
                    INSERT INTO portaqor.staff_session (key_hash, tenant_id, object_id, display_name, role, expires_at)
                    VALUES ($1, $2, $3, $4, $5, now() + $6)
                    """)
                {
                    Parameters =
                    {
                        Hash(SHA256.HashData(key)),
                        Tenant(),
                        new() { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid },
                        new() { Value = name, NpgsqlDbType = NpgsqlDbType.Text },
                        Role(role),
                        Lifetime(),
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
    /// <param name="http">The request.</param>
    /// <param name="use">What the request is for.</param>
    /// <param name="cancellationToken">Ends the question.</param>
    public async Task<StaffSession?> FindAsync(HttpContext http, StaffUse use, CancellationToken cancellationToken)
    {
        if (HashOf(http) is not { } hash || await ReadAsync(hash, cancellationToken) is not (var session, var age, var checkedAt, var asked, var needsTouch)) return null;
        // An open overview refreshes itself for hours, also when nobody is there.
        if (use is not StaffUse.Refresh && needsTouch) await SeeAsync(hash, cancellationToken);
        // A role that was taken away must not change anything any more, so an older answer is only good for looking.
        if (use is not StaffUse.Change && _confirmed > TimeSpan.Zero && age <= _confirmed) return session;
        StaffRole? role;
        try
        {
            role = await roles.FindAsync(session.ObjectId, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
        {
            // While waiting, offline access may have expired or another instance may have changed the role.
            if (await ReadAsync(hash, cancellationToken) is not (var current, var currentAge, _, _, _) || current.ObjectId != session.ObjectId) return null;
            if (_viewing == TimeSpan.Zero || currentAge > _viewing) throw;
            return current with { IsConfirmed = false, RoleAge = currentAge };
        }

        return await RenewAsync(hash, session, use, role, checkedAt, asked, cancellationToken);
    }

    private async Task<StaffSession?> RenewAsync(byte[] hash, StaffSession session, StaffUse use, StaffRole? role, DateTime checkedAt, DateTime asked, CancellationToken cancellationToken)
    {
        if (role is null)
        {
            // In every browser of this person.
            await EndAllAsync(session.ObjectId, cancellationToken);
            return use is StaffUse.Change ? session with { IsConfirmed = false, IsRevoked = true } : null;
        }

        // A sign-out, expiry or another instance's role check can race the Dataverse lookup.
        var renewed = await RunAsync(
            [new("""
                WITH mine AS (
                    UPDATE portaqor.staff_session SET role = $3, role_checked_at = clock_timestamp()
                     WHERE key_hash = $1 AND tenant_id = $2 AND role_checked_at = $4 AND expires_at > clock_timestamp()
                       AND created_at > clock_timestamp() - $6 AND seen_at > clock_timestamp() - $7
                    RETURNING object_id
                ), others AS (
                    -- The answer is about the person. In an outage another browser would still have the role of before.
                    UPDATE portaqor.staff_session s SET role = $3, role_checked_at = clock_timestamp()
                      FROM mine WHERE s.object_id = mine.object_id AND s.tenant_id = $2 AND s.key_hash <> $1 AND s.role_checked_at < $5
                )
                SELECT object_id FROM mine
                """) { Parameters = { Hash(hash), Tenant(), Role(role.Value), Time(checkedAt), Time(asked), Lifetime(), Idle() } }],
            cancellationToken);
        if (renewed.Count == 1) return session with { Role = role.Value };

        if (await ReadAsync(hash, cancellationToken) is not (var latest, var latestAge, var confirmedAt, _, _)
            || latest.ObjectId != session.ObjectId || (_confirmed == TimeSpan.Zero ? confirmedAt < asked : latestAge > _confirmed)) return null;
        return role is StaffRole.Viewer ? latest with { Role = StaffRole.Viewer } : latest;
    }

    private async Task<(StaffSession Session, TimeSpan Age, DateTime CheckedAt, DateTime Now, bool NeedsTouch)?> ReadAsync(byte[] hash, CancellationToken cancellationToken)
    {
        var rows = await RunAsync(
            [
                new("""
                    SELECT object_id, display_name, role, role_checked_at, clock_timestamp() - role_checked_at AS role_age, clock_timestamp() AS asked_at,
                           seen_at < clock_timestamp() - interval '1 minute' AS needs_touch
                      FROM portaqor.staff_session WHERE
                    """ + " " + IsAlive) { Parameters = { Hash(hash), Tenant(), Idle(), Lifetime() } },
            ],
            cancellationToken);
        if (rows is not [var row]) return null;
        var session = new StaffSession(row.Id("object_id")!.Value, row.Text("display_name")!, Enum.Parse<StaffRole>(row.Text("role")!, ignoreCase: true), IsConfirmed: true);
        return (session, row.Duration("role_age")!.Value, row.Time("role_checked_at")!.Value, row.Time("asked_at")!.Value, row.Is("needs_touch"));
    }

    /// <summary>Whose session the request shows, without renewing or checking it.</summary>
    public async Task<Guid?> FindOwnerAsync(HttpContext http, CancellationToken cancellationToken) =>
        HashOf(http) is { } hash
        && await RunAsync([new("SELECT object_id FROM portaqor.staff_session WHERE " + IsAlive) { Parameters = { Hash(hash), Tenant(), Idle(), Lifetime() } }], cancellationToken) is [var row]
            ? row.Id("object_id")
            : null;

    /// <summary>Ends the session on every instance.</summary>
    public async Task EndAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (HashOf(http) is { } hash) await RunAsync([End(hash)], cancellationToken);
        http.Response.Cookies.Delete(Cookie, CookieOptions);
    }

    /// <summary>Who is signed in now: one row for each person, without a key.</summary>
    public Task<IReadOnlyList<AdminRow>> ListAsync(CancellationToken cancellationToken) => RunAsync(
        [
            new("""
                SELECT object_id, (array_agg(display_name ORDER BY created_at DESC))[1] AS display_name, (array_agg(role ORDER BY role_checked_at DESC))[1] AS role,
                       count(*) AS sessions, min(created_at) AS created_at, max(seen_at) AS seen_at, max(role_checked_at) AS role_checked_at,
                       max(least(expires_at, seen_at + $2, created_at + $3)) AS ends_at,
                       count(*) OVER () AS total
                  FROM portaqor.staff_session WHERE tenant_id = $1 AND expires_at > clock_timestamp() AND seen_at > clock_timestamp() - $2
                   AND created_at > clock_timestamp() - $3
                 GROUP BY object_id ORDER BY max(seen_at) DESC, object_id LIMIT 200
                """) { Parameters = { Tenant(), Idle(), Lifetime() } },
        ],
        cancellationToken);

    /// <summary>Ends every session of one person on every instance, in the unit of work that audits it. Without a session it is a conflict.</summary>
    public void EndAll(UnitOfWork work, Guid objectId) => work.Add(
        WorkPhase.Write,
        """
        WITH ended AS (DELETE FROM portaqor.staff_session WHERE object_id = $1 AND tenant_id = $2 RETURNING 1)
        SELECT portaqor.require(EXISTS (SELECT 1 FROM ended), 'PQ004')
        """,
        [DbValue.Of(objectId), DbValue.Of(_tenantId)]);

    private Task<IReadOnlyList<AdminRow>> EndAllAsync(Guid objectId, CancellationToken cancellationToken) => RunAsync(
        [new("DELETE FROM portaqor.staff_session WHERE object_id = $1 AND tenant_id = $2") { Parameters = { new() { Value = objectId, NpgsqlDbType = NpgsqlDbType.Uuid }, Tenant() } }],
        cancellationToken);

    /// <summary>Written once a minute at most, so reading pages stays cheap.</summary>
    private Task<IReadOnlyList<AdminRow>> SeeAsync(byte[] hash, CancellationToken cancellationToken) => RunAsync(
        [
            new("UPDATE portaqor.staff_session SET seen_at = clock_timestamp() WHERE " + IsAlive + " AND seen_at < clock_timestamp() - interval '1 minute'")
            {
                Parameters = { Hash(hash), Tenant(), Idle(), Lifetime() },
            },
        ],
        cancellationToken);

    private NpgsqlParameter Lifetime() => new() { Value = _lifetime, NpgsqlDbType = NpgsqlDbType.Interval };

    private NpgsqlParameter Idle() => new() { Value = _idle, NpgsqlDbType = NpgsqlDbType.Interval };

    private static NpgsqlParameter Time(DateTime at) => new() { Value = at, NpgsqlDbType = NpgsqlDbType.TimestampTz };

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
