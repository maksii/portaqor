using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>Somebody who is signed in at the identity provider.</summary>
internal sealed record Person(Guid ObjectId, string Name);

/// <summary>
/// An OpenID Connect provider with one tenant, one application and at most one person, who is signed in already. It checks what a strict provider
/// checks: redirect address, PKCE, one use of a code, and the proof of the application.
/// </summary>
internal sealed class FakeIdentityProvider : IAsyncDisposable
{
    public const string ClientId = "11111111-2222-4333-8444-555555555555";
    public const string ClientSecret = "invented-staff-secret";

    private readonly WebApplication _app;
    private readonly RSA _key = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, (IQueryCollection Request, Person Person)> _codes = new();

    private readonly string? _host;

    private FakeIdentityProvider(X509Certificate2? certificate, IPAddress address, string? host)
    {
        _host = host;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, 0, listen =>
        {
            if (certificate is not null) listen.UseHttps(certificate);
        }));
        _app = builder.Build();
        var tenant = $"/{TenantId:D}/v2.0";
        _app.MapGet($"{tenant}/.well-known/openid-configuration", http => http.Response.WriteAsJsonAsync(new Dictionary<string, object>
        {
            ["issuer"] = $"{Address(http)}{tenant}",
            ["authorization_endpoint"] = $"{Address(http)}{tenant}/authorize",
            ["token_endpoint"] = $"{Address(http)}{tenant}/token",
            ["jwks_uri"] = $"{Address(http)}{tenant}/keys",
        }));
        _app.MapGet($"{tenant}/keys", http =>
        {
            var key = _key.ExportParameters(false);
            return http.Response.WriteAsJsonAsync(new
            {
                keys = new[] { new { kty = "RSA", use = "sig", kid = "k1", n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) } },
            });
        });
        _app.MapGet($"{tenant}/authorize", Authorize);
        _app.MapPost($"{tenant}/token", TokenAsync);
    }

    public Guid TenantId { get; } = new("7e0a0000-0000-4000-8000-0000000000aa");

    /// <summary>Who is signed in. Null: the person refuses.</summary>
    public Person? Person { get; set; }

    /// <summary>The certificate that the application must use in place of its secret.</summary>
    public X509Certificate2? ClientCertificate { get; set; }

    /// <summary>Changes the ID token before it is signed.</summary>
    public Action<Dictionary<string, object>> Change { get; set; } = _ => { };

    /// <summary>Signs with another key than the published one.</summary>
    public RSA? WrongKey { get; set; }

    /// <summary>The last request of the browser.</summary>
    public IQueryCollection? LastRequest { get; private set; }

    /// <summary>The last form that the application sent for a token.</summary>
    public IFormCollection? LastExchange { get; private set; }

    private Uri Url => new(_app.Urls.Single());

    public string Authority => $"{Url.Scheme}://{_host ?? Url.Host}:{Url.Port}/{TenantId:D}/v2.0";

    /// <param name="certificate">For TLS. Null: plain HTTP.</param>
    /// <param name="address">Where it listens. Null: only on this machine.</param>
    /// <param name="host">Its public name. Null: the address.</param>
    public static async Task<FakeIdentityProvider> StartAsync(X509Certificate2? certificate = null, IPAddress? address = null, string? host = null)
    {
        var provider = new FakeIdentityProvider(certificate, address ?? IPAddress.Loopback, host);
        await provider._app.StartAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    /// <summary>An access token for the data of the staff page, as another tool of the organization gets one.</summary>
    /// <param name="person">Whose it is.</param>
    /// <param name="audience">The application ID of the data.</param>
    /// <param name="change">Changes the claims before they are signed.</param>
    public string AccessToken(Person person, string audience, Action<Dictionary<string, object>>? change = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = $"pairwise-{person.ObjectId:N}", ["oid"] = person.ObjectId.ToString("D"), ["tid"] = TenantId.ToString("D"), ["iss"] = Authority, ["aud"] = audience,
            ["azp"] = "99999999-2222-4333-8444-555555555555", ["scp"] = "Data.Read", ["ver"] = "2.0",
        };
        change?.Invoke(claims);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims, SigningCredentials = new SigningCredentials(new RsaSecurityKey(WrongKey ?? _key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _key.Dispose();
    }

    private Task Authorize(HttpContext http)
    {
        var request = LastRequest = http.Request.Query;
        if (request["client_id"] != ClientId || request["response_type"] != "code" || request["code_challenge_method"] != "S256"
            || request["code_challenge"].ToString().Length != 43 || request["nonce"].Count != 1 || request["state"].Count != 1
            || !request["scope"].ToString().Split(' ').Contains("openid") || !request["redirect_uri"].ToString().EndsWith("/admin/signin-oidc", StringComparison.Ordinal))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return http.Response.WriteAsync("The request is not valid.");
        }

        var answer = new Dictionary<string, string?> { ["state"] = request["state"] };
        if (Person is null)
        {
            answer["error"] = "access_denied";
        }
        else
        {
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            _codes[code] = (request, Person);
            answer["code"] = code;
        }

        http.Response.Redirect(QueryHelpers.AddQueryString(request["redirect_uri"].ToString(), answer));
        return Task.CompletedTask;
    }

    private async Task TokenAsync(HttpContext http)
    {
        var form = LastExchange = await http.Request.ReadFormAsync(http.RequestAborted);
        if (!await IsApplicationAsync(http, form) || form["client_id"] != ClientId || form["grant_type"] != "authorization_code" || !_codes.TryRemove(form["code"].ToString(), out var issued)
            || form["redirect_uri"] != issued.Request["redirect_uri"]
            || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != issued.Request["code_challenge"])
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { error = "invalid_grant" });
            return;
        }

        var claims = new Dictionary<string, object>
        {
            ["sub"] = $"pairwise-{issued.Person.ObjectId:N}", ["oid"] = issued.Person.ObjectId.ToString("D"), ["tid"] = TenantId.ToString("D"), ["name"] = issued.Person.Name,
            ["preferred_username"] = "somebody@staff.example.test", ["nonce"] = issued.Request["nonce"].ToString(),
            ["iss"] = $"{Address(http)}/{TenantId:D}/v2.0", ["aud"] = ClientId,
        };
        Change(claims);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(WrongKey ?? _key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
        await http.Response.WriteAsJsonAsync(new { id_token = token, access_token = "not-for-anybody", token_type = "Bearer", expires_in = 3600 });
    }

    private async Task<bool> IsApplicationAsync(HttpContext http, IFormCollection form)
    {
        if (ClientCertificate is null) return form["client_secret"] == ClientSecret;
        if (form["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer" || form.ContainsKey("client_secret")) return false;
        var assertion = form["client_assertion"].ToString();
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(assertion, new TokenValidationParameters
        {
            ValidAlgorithms = [SecurityAlgorithms.RsaSsaPssSha256], IssuerSigningKey = new X509SecurityKey(ClientCertificate), ValidIssuer = ClientId,
            ValidAudience = $"{Address(http)}/{TenantId:D}/v2.0/token", RequireExpirationTime = true,
        });
        return result.IsValid && (string)result.Claims["sub"] == ClientId && result.Claims.ContainsKey("jti")
            && new JsonWebToken(assertion).GetHeaderValue<string>("x5t#S256") == Base64UrlEncoder.Encode(ClientCertificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    private static string Address(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}";
}
