using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class FakePortalTests : IAsyncLifetime
{
    private readonly FakePortal _portal = new("portal-client", "portal.example.test");
    private readonly PortalContact _contact = new(Guid.NewGuid());

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _portal.DisposeAsync();

    /// <summary>The checks that the evidence of the token work found necessary, written here independently of Portaqor.</summary>
    private async Task<string?> SubjectAsync(string token)
    {
        if (token.Length > 8192 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return null;
        using var key = RSA.Create();
        key.ImportFromPem(_portal.Key.PublicPem);
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidAlgorithms = ["RS256"], ValidTypes = ["JWT"], IssuerSigningKey = new RsaSecurityKey(key.ExportParameters(false)), ValidateIssuerSigningKey = true,
            ValidIssuer = _portal.Issuer, ValidAudience = _portal.ClientId, ClockSkew = TimeSpan.FromSeconds(60),
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || jwt.TryGetHeaderValue<object>("crit", out _)) return null;
        var claims = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(token.Split('.')[1]));
        return jwt.Audiences.Count() == 1 && jwt.TryGetPayloadValue<string>("appid", out var app) && app == _portal.ClientId && claims.Split("\"sub\"").Length == 2
            && Guid.TryParseExact(jwt.Subject, "D", out var id) && id != Guid.Empty ? jwt.Subject : null;
    }

    [Fact]
    public async Task A_portal_can_limit_history_and_clear_it_without_interrupting_authentication()
    {
        _portal.Capture = new() { Include = request => request.Method == "GET", Limit = 1 };
        await _portal.StartAsync();
        using var client = new HttpClient();
        using var first = await client.GetAsync(_portal.PublicKeyUrl);
        using var second = await client.GetAsync(_portal.PublicKeyUrl);
        Assert.Equal(2, Assert.Single(_portal.Requests).Number);
        _portal.ClearRequests();
        Assert.Empty(_portal.Requests);
        Assert.Equal(_contact.Id.ToString("D"), await SubjectAsync(_portal.Create(_contact, "nonce").Sign()));
    }

    [Fact]
    public async Task A_correct_token_is_accepted() =>
        Assert.Equal(_contact.Id.ToString("D"), await SubjectAsync(_portal.Create(_contact, "nonce").Sign()));

    [Fact]
    public async Task Every_hostile_token_is_refused()
    {
        var hostile = _portal.HostileTokens(_contact);
        Assert.True(hostile.Count > 45);
        Assert.Equal(hostile.Count, hostile.Select(t => t.Name).Distinct().Count());
        foreach (var token in hostile) Assert.True(await SubjectAsync(token.Text) is null, token.Name);
    }

    /// <summary>A test token must be wrong in one thing only, or it proves nothing about that thing.</summary>
    [Fact]
    public void Hostile_claims_carry_a_good_signature()
    {
        string[] signed = ["other issuer", "client ID in capitals", "expired", "sub missing", "sub twice", "several audiences", "unknown critical extension", "other typ"];
        foreach (var token in _portal.HostileTokens(_contact).Where(t => signed.Contains(t.Name)))
        {
            var parts = token.Text.Split('.');
            Assert.True(_portal.Key.Rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64UrlEncoder.DecodeBytes(parts[2]), HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1), token.Name);
        }
    }

    [Fact]
    public async Task A_new_key_replaces_the_published_one()
    {
        await _portal.StartAsync();
        using var client = new HttpClient();
        var old = _portal.Token(_contact.Id);
        Assert.Equal(_portal.Keys[0].PublicPem, await client.GetStringAsync(_portal.PublicKeyUrl));
        _portal.Rotate();
        Assert.Equal(_portal.Keys[1].PublicPem, await client.GetStringAsync(_portal.PublicKeyUrl));
        Assert.Null(await SubjectAsync(old));
        Assert.NotNull(await SubjectAsync(_portal.Token(_contact.Id)));
        Assert.Equal(2, _portal.Requests.Count);
        Assert.Contains("BEGIN CERTIFICATE", _portal.Key.CertificatePem(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", _portal.Key.CertificatePem(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_token_address_depends_on_session_and_certificate()
    {
        await _portal.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        async Task<HttpResponseMessage> PostAsync(string? cookie, bool script = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_portal.TokenUrl}?client_id=portal-client&state=s&nonce=n");
            if (script) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            return await client.SendAsync(request);
        }

        var cookie = _portal.SignIn(_contact);
        using var token = await PostAsync(cookie);
        Assert.Equal(_contact.Id.ToString("D"), await SubjectAsync(await token.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(null, script: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(_portal.TokenUrl)).StatusCode);

        _portal.HasCertificate = false;
        using var broken = await PostAsync(cookie);
        Assert.Contains("PortalSTS0018", await broken.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        _portal.SignOutAll();
        Assert.True((await PostAsync(cookie)).Headers.Contains("X-Responded-JSON"));
        _portal.Faults.Next(Reply.Status(500));
        Assert.Equal(HttpStatusCode.InternalServerError, (await PostAsync(cookie)).StatusCode);
    }
}
