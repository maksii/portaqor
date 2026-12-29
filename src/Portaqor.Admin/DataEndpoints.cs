using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;

namespace Portaqor.Admin;

/// <summary>
/// The optional read-only interface below <c>/admin/data</c> for another support tool. It takes an access token of Entra ID in place of the session,
/// asks Dataverse for the same two roles, and answers what the pages show. Nothing can be changed here.
/// </summary>
internal sealed partial class DataEndpoints(
    IOptionsMonitor<OpenIdConnectOptions> options, StaffRoles roles, StaffData data, DashboardData dashboard, PortaqorSettings settings, SiteRegistry sites, TimeProvider time, ILogger<DataEndpoints> logger)
{
    public const string Path = "/admin/data";

    private const int LongestToken = 16 * 1024;
    private readonly int _mostRows = settings.Admin!.DataPageSize;

    /// <summary>A tool asks several times for one page, and each time Dataverse would be asked for the role.</summary>
    private readonly TimeSpan _roleAge = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(1).Ticks, settings.Admin!.RoleCache.Ticks));

    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = LongestToken };

    private readonly ConcurrentDictionary<Guid, (long At, StaffRole Role)> _known = new();

    public Task ListAsync(HttpContext http, DataList list) => AnswerAsync(http, list.Name, async cancellationToken =>
    {
        var filters = list.Filters(new PageRequest(http, null!, settings.Admin!));
        var limit = Math.Min(AdminQueries.PageSize, _mostRows);
        if (filters.IsWrong) return Wrong("A filter has a value that cannot be used.");
        if (filters.Unknown(http.Request.Query.Keys.Except(["before", "limit"])) is { } unknown) return NoFilter(unknown);
        if (http.Request.Query.ContainsKey("before") && filters.Filter.Before is null) return Wrong("'before' must be the value of 'next' in an earlier answer.");
        if (http.Request.Query.ContainsKey("limit") && (!int.TryParse(http.Request.Query["limit"], out limit) || limit < 1 || limit > _mostRows)) return Wrong($"'limit' must be a number from 1 to {_mostRows}.");
        var page = await list.ReadAsync(filters.Filter, limit, cancellationToken);
        return new JsonObject { ["items"] = StaffData.ToJson(page.Rows, list.Fields), ["next"] = page.HasMore ? JsonValue.Create(page.Rows[^1].Id(list.Cursor)) : null };
    });

    public Task JobAsync(HttpContext http) => AnswerAsync(http, "job", async cancellationToken =>
        await data.JobAsync(Guid.Parse((string)http.Request.RouteValues["id"]!), cancellationToken) ?? Problem(StatusCodes.Status404NotFound, "There is no job with this ID."));

    public Task OverviewAsync(HttpContext http) => AnswerAsync(http, "overview", async cancellationToken =>
    {
        if (http.Request.Query.Keys.FirstOrDefault(name => name is not ("environment" or "site")) is { } unknown) return NoFilter(unknown);
        string? environment = Query("environment"), site = Query("site");
        if (environment is not null && sites.FindEnvironment(environment) is null || site is not null && (sites.Find(site) is not { } found || environment is not null && found.Environment.Name != environment)) return Wrong("This environment or site does not exist.");
        var now = await dashboard.ReadAsync(environment, site, cancellationToken);
        return new JsonObject
        {
            ["at"] = now.At,
            ["paused"] = settings.Paused,
            ["contacts"] = now.Contacts,
            ["streams"] = now.Streams,
            ["running"] = now.Running,
            ["queued"] = now.Queued,
            ["ready"] = now.Ready,
            ["waiting"] = now.Waiting,
            ["requests"] = now.Activity.Sum(minute => minute.Requests),
            ["errors"] = now.Activity.Sum(minute => minute.Errors),
            ["instances"] = now.Instances.Count(row => row.Is("alive")),
            ["connections"] = new JsonObject(now.Dependencies.Select(entry => KeyValuePair.Create(entry.Key, (JsonNode?)entry.Value))),
            ["services"] = new JsonArray([.. now.Services.Select(service => (JsonNode)new JsonObject
            {
                ["name"] = service.Name, ["calls"] = service.Calls, ["failures"] = service.Failures, ["averageMs"] = service.AverageMs, ["lastFailure"] = service.LastFailure, ["failing"] = service.IsFailing,
            })]),
            ["signals"] = new JsonArray([.. now.Signals.Select(signal => (JsonNode)new JsonObject { ["critical"] = signal.Critical, ["title"] = signal.Title, ["advice"] = signal.Advice })]),
        };

        string? Query(string name) => http.Request.Query[name].ToString() is { Length: > 0 } value ? value : null;
    });

    private async Task AnswerAsync(HttpContext http, string page, Func<CancellationToken, Task<JsonObject>> read)
    {
        var cancellationToken = http.RequestAborted;
        if (await ReadTokenAsync(http, cancellationToken) is not { } person)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            await WriteAsync(http, StatusCodes.Status401Unauthorized, "Send a valid access token for this service.");
            return;
        }

        http.Items[typeof(StaffSession)] = $"staff:{person:D}";
        if (await RoleAsync(person, cancellationToken) is not { } role)
        {
            LogNoRole(logger, person, sites.Primary.Name, $"staff:{person:D}");
            await WriteAsync(http, StatusCodes.Status403Forbidden, "This account has no Portaqor role.");
            return;
        }

        if (role is StaffRole.Viewer && (settings.Admin!.DataAdminsOnly || !settings.Admin.ViewerPages.Contains(page)))
        {
            LogRefused(logger, "This role cannot read this data.", sites.Primary.Name, $"staff:{person:D}");
            await WriteAsync(http, StatusCodes.Status403Forbidden, "Your role does not have access to this data.");
            return;
        }

        var answer = await read(cancellationToken);
        if (answer.Remove(Failure, out var status)) http.Response.StatusCode = (int)status!;
        await http.Response.WriteAsJsonAsync(answer, JsonSerializerOptions.Web, cancellationToken);
    }

    private const string Failure = "$status";

    private static JsonObject NoFilter(string name) => Wrong($"There is no filter '{(name.Length > 50 ? name[..50] : name)}'.");

    private static JsonObject Wrong(string message) => Problem(StatusCodes.Status400BadRequest, message);

    private static JsonObject Problem(int status, string message) => new() { [Failure] = status, ["message"] = message };

    public static Task WriteAsync(HttpContext http, int status, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { message }, JsonSerializerOptions.Web, http.RequestAborted);
    }

    private async Task<StaffRole?> RoleAsync(Guid person, CancellationToken cancellationToken)
    {
        if (_known.TryGetValue(person, out var known) && time.GetElapsedTime(known.At) < _roleAge) return known.Role;
        var now = time.GetTimestamp();
        if (await roles.FindAsync(person, cancellationToken) is not { } role)
        {
            _known.TryRemove(person, out _);
            return null;
        }

        // Only people with a role get here, so this stays small.
        if (_roleAge > TimeSpan.Zero) _known[person] = (now, role);
        return role;
    }

    /// <summary>The object ID in a valid token. Null without one. Why it is refused is only logged.</summary>
    private async Task<Guid?> ReadTokenAsync(HttpContext http, CancellationToken cancellationToken)
    {
        const string Scheme = "Bearer ";
        if (http.Request.Headers.Authorization is not [{ } header] || !header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) || header.Length > LongestToken) return null;
        var token = header[Scheme.Length..].Trim();
        var manager = options.Get(StaffSignIn.Scheme).ConfigurationManager!;
        TokenValidationResult result;
        try
        {
            result = await CheckAsync(token);
            if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
            {
                // The provider has changed its keys. The manager itself limits how often it asks.
                manager.RequestRefresh();
                result = await CheckAsync(token);
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "The metadata of the identity provider for staff cannot be read.", exception);
        }

        var claims = result.Claims;
        // An ID token can have roles, but it never names a program that asked for access.
        var isAccess = result.IsValid && (claims.ContainsKey("scp") || claims.ContainsKey("roles")) && (claims.ContainsKey("azp") || claims.ContainsKey("appid"));
        if (isAccess && Id("tid") == Guid.Parse(settings.Admin!.TenantId) && Id("oid") is { } person) return person;
        LogRefused(logger, result.IsValid ? "The token is no access token of this tenant with an object ID." : result.Exception?.GetType().Name ?? "unknown", sites.Primary.Name, "staff:unknown");
        return null;

        Guid? Id(string claim) => claims.TryGetValue(claim, out var value) && value is string text && Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : null;

        async Task<TokenValidationResult> CheckAsync(string value)
        {
            var provider = await manager.GetConfigurationAsync(cancellationToken);
            return await Handler.ValidateTokenAsync(value, new TokenValidationParameters
            {
                ValidIssuer = provider.Issuer,
                ValidAudience = settings.Admin!.DataAudience,
                IssuerSigningKeys = provider.SigningKeys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                LifetimeValidator = (notBefore, expires, _, _) =>
                {
                    var now = time.GetUtcNow().UtcDateTime;
                    return expires is { } end && end > now - Skew && !(notBefore > now + Skew);
                },
            });
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A request for staff data was refused: {Reason} {Environment}/-, {Originator}.")]
    private static partial void LogRefused(ILogger logger, string reason, string environment, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The account {ObjectId} asked for staff data without one of the two roles. {Environment}/-, {Originator}.")]
    private static partial void LogNoRole(ILogger logger, Guid objectId, string environment, string originator);
}
