using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Sigil;

namespace Portaqor.Rift;

/// <summary>
/// Checks the access tokens of calling systems. A right audience proves little, because every application of a tenant can get such a token: the
/// client must be a configured one. Singleton, safe for concurrent use.
/// </summary>
internal sealed partial class CallerTokens : IDisposable
{
    private const string Scheme = "Bearer ";
    private const int MaxLength = 8192;
    private static readonly TimeSpan ClockDifference = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Warning = TimeSpan.FromDays(30);
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = MaxLength };

    /// <summary>The names under which Entra ID (1.0 and 2.0) and RFC 9068 tell who asked for the token.</summary>
    private static readonly string[] ClientClaims = ["appid", "azp", "client_id"];

    private readonly HttpClient _http = new(OutboundTransport.CreateUnchecked()) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
    private readonly FrozenDictionary<string, Issuer> _issuers;
    private readonly IHostEnvironment _host;
    private readonly TimeProvider _time;

    public CallerTokens(Registrations registrations, IHostEnvironment host, TimeProvider time)
    {
        (_host, _time) = (host, time);
        _issuers = registrations.Callers.Values.Where(caller => caller.SignIn.Kind is CallerSignInKind.OAuth)
            .ToFrozenDictionary(caller => caller.Name, Create, StringComparer.Ordinal);
    }

    /// <summary>Reads configured keys, and reports issuers that cannot work.</summary>
    public async Task LoadAsync(StartupReport report, CancellationToken cancellationToken)
    {
        foreach (var issuer in _issuers.Values)
        {
            var settings = issuer.Settings;
            if (issuer.Published is null) await LoadAsync(issuer, report, cancellationToken);
            else if (!IsPossible(settings.Issuer!)) report.Error($"{settings.Path}:Issuer must be the exact https address in the tokens, or PublicKeys must have the keys of the issuer.");
            if (issuer.IsEntra && issuer.Tenant is null) report.Error($"{settings.Path}:Issuer must contain the ID of the tenant, or TenantId must have it.");
        }
    }

    /// <summary>The configured keys of a caller that end soon or have ended.</summary>
    public IReadOnlyCollection<string> Endings(string caller) =>
        _issuers.TryGetValue(caller, out var issuer) ? [.. issuer.Configured.Select(entry => Ending(entry.Path, entry.EndsAt)).OfType<string>()] : [];

    private string? Ending(string path, DateTimeOffset? endsAt)
    {
        var now = _time.GetUtcNow();
        if (endsAt is not { } end || end - now >= Warning) return null;
        return end > now ? $"The key in {path} ends on {end:yyyy-MM-dd}. Add the next one." : $"The key in {path} ended on {end:yyyy-MM-dd} and is not accepted any more.";
    }

    /// <summary>
    /// Throws <see cref="CallerRefusedException"/>, or <see cref="ErrorCode.Unavailable"/> when the issuer does not tell its keys.
    /// </summary>
    /// <remarks><c>authorization</c>: The header, null when it is missing or appears twice.</remarks>
    public async Task CheckAsync(string caller, string? authorization, CancellationToken cancellationToken)
    {
        if (authorization is null || !authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) || authorization.Length > MaxLength)
            throw new CallerRefusedException("The token is missing.");
        var token = authorization[Scheme.Length..];
        var issuer = _issuers[caller];
        JsonWebToken jwt;
        try
        {
            jwt = Handler.ReadJsonWebToken(token);
        }
        catch (Exception)
        {
            // The parser throws several types, and the text can contain a part of the token.
            throw new CallerRefusedException("The token cannot be read.");
        }

        // Before anything is asked at the issuer, so that strangers cannot cause requests with any text. "crit" names rules that nobody here knows.
        if (jwt.Issuer != issuer.Settings.Issuer || jwt.Alg != SecurityAlgorithms.RsaSha256 || jwt.TryGetHeaderValue<object>("crit", out _))
            throw new CallerRefusedException("The token has another issuer, algorithm or form.");
        var result = await Handler.ValidateTokenAsync(jwt, Parameters(issuer, await KeysAsync(issuer, jwt, cancellationToken)));
        if (!result.IsValid) throw new CallerRefusedException($"The token is not valid: {result.Exception?.GetType().Name}.");
        CheckClient(issuer, jwt);
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var issuer in _issuers.Values) issuer.Published?.Dispose();
    }

    private static void CheckClient(Issuer issuer, JsonWebToken jwt)
    {
        var clients = ClientClaims.Select(claim => jwt.TryGetPayloadValue<string>(claim, out var client) ? client : null).OfType<string>().ToList();
        if (clients.Count == 0 || clients.Any(client => !issuer.Settings.ClientIds.Any(allowed => SameId(client, allowed))))
            throw new CallerRefusedException("The token belongs to a client that is not in ClientIds.");
        if (issuer.Tenant is { } tenant && (!jwt.TryGetPayloadValue<string>("tid", out var tid) || !SameId(tid, tenant)))
            throw new CallerRefusedException("The token belongs to another tenant.");
        // Entra ID writes scp only when a person signed in, and a person is not the calling system.
        if ((issuer.IsEntra || IsOfEntra(jwt)) && jwt.TryGetPayloadValue<object>("scp", out _)) throw new CallerRefusedException("The token was given to a person and not to the client itself.");
    }

    // Only canonical GUIDs have case-insensitive spelling. Other issuers may distinguish clients by case.
    private static bool SameId(string? value, string allowed) =>
        value == allowed || (value is { Length: 36 } && Guid.TryParseExact(value, "D", out _) && value.Equals(allowed, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A version 2.0 token of Entra ID by what it says, for an issuer whose host name does not tell it, such as an external tenant with its own domain.
    /// Other issuers give "scp" to programs too, so "scp" alone says nothing.
    /// </summary>
    private static bool IsOfEntra(JsonWebToken jwt) => jwt.TryGetPayloadValue<object>("ver", out var version) && version is "2.0" && jwt.TryGetPayloadValue<object>("tid", out _);

    private async Task<IReadOnlyCollection<SecurityKey>> KeysAsync(Issuer issuer, JsonWebToken jwt, CancellationToken cancellationToken) =>
        issuer.Published is { } published ? await published.GetAsync(jwt.Kid, cancellationToken)
            : [.. from entry in issuer.Configured where !(entry.EndsAt <= _time.GetUtcNow()) select entry.Key];

    private TokenValidationParameters Parameters(Issuer issuer, IReadOnlyCollection<SecurityKey> keys) => new()
    {
        ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        ValidTypes = ["JWT", "at+jwt"],
        IssuerSigningKeys = keys,
        TryAllIssuerSigningKeys = true,
        ValidateIssuerSigningKey = true,
        RequireSignedTokens = true,
        ValidIssuer = issuer.Settings.Issuer,
        ValidAudience = issuer.Settings.Audience,
        IgnoreTrailingSlashWhenValidatingAudience = false,
        RequireAudience = true,
        RequireExpirationTime = true,
        // The rule of the library, with the clock of the service.
        LifetimeValidator = (notBefore, expires, _, _) =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            return expires >= now - ClockDifference && !(notBefore >= expires) && !(notBefore > now + ClockDifference);
        },
    };

    private Issuer Create(CallerDefinition caller)
    {
        var settings = caller.Settings;
        var address = settings.Issuer!;
        var isEntra = EntraHosts().IsMatch(address);
        var tenant = settings.TenantId ?? (isEntra && Tenant().Match(address) is { Success: true } match ? match.Value : null);
        var published = settings.PublicKeys.Count == 0 ? new IssuerKeys(caller.Name, address, _http, _time) : null;
        return new Issuer(settings, isEntra, tenant, published);
    }

    private async Task LoadAsync(Issuer issuer, StartupReport report, CancellationToken cancellationToken)
    {
        var keys = new List<(SecurityKey, DateTimeOffset?, string)>();
        foreach (var settings in issuer.Settings.PublicKeys)
        {
            try
            {
                var (key, endsAt) = PublicKeyFile.Read(await File.ReadAllTextAsync(Path.Combine(_host.ContentRootPath, settings.File), cancellationToken));
                // The whole last day counts.
                endsAt ??= settings.ExpiresOn is { } last ? new DateTimeOffset(last.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero) : null;
                if (Ending(settings.Path, endsAt) is { } ending) report.Warning(ending);
                keys.Add((new RsaSecurityKey(key), endsAt, settings.Path));
            }
            catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException)
            {
                report.Error($"{settings.Path}: '{settings.File}' {(exception is FormatException ? "is not one RSA public key or certificate in PEM form" : "cannot be read")}.");
            }
        }

        issuer.Configured = keys;
    }

    private static bool IsPossible(string issuer) => Uri.TryCreate(issuer, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.IsLoopback);

    [GeneratedRegex(@"\Ahttps://(login\.microsoftonline\.(com|us)|sts\.windows\.net|login\.partner\.microsoftonline\.cn|sts\.chinacloudapi\.cn|[A-Za-z0-9-]+\.ciamlogin\.com)/", RegexOptions.CultureInvariant)]
    private static partial Regex EntraHosts();

    [GeneratedRegex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Tenant();

    /// <remarks>
    /// <c>Tenant</c>: Compared with <c>tid</c>. Null when the issuer has no tenants.<br/>
    /// <c>Published</c>: Null when the keys are configured.
    /// </remarks>
    private sealed record Issuer(CallerSettings Settings, bool IsEntra, string? Tenant, IssuerKeys? Published)
    {
        /// <summary>Empty until they are read, so nobody gets in before.</summary>
        public IReadOnlyCollection<(SecurityKey Key, DateTimeOffset? EndsAt, string Path)> Configured { get; set; } = [];
    }
}
