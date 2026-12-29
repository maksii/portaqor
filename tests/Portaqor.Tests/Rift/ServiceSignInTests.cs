using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Web;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.TestKit;

namespace Portaqor.Tests.Rift;

/// <summary>Sign-in with tokens: client credentials with a secret or certificate, and the managed identity of the host.</summary>
public sealed class ServiceSignInTests : IAsyncLifetime
{
    private readonly List<OutboundHost> _hosts = [];
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-rift-").FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private FakeService _service = null!;
    private FakeReceiver _receiver = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => (_service, _receiver) = (await FakeService.StartAsync(), await FakeReceiver.StartAsync());

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        await _service.DisposeAsync();
        await _receiver.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task One_token_serves_all_calls_until_shortly_before_its_end()
    {
        _service.Client = ("portaqor", "secret-1");
        var host = WithSecret();

        var responses = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => host.Client().GetAsync("orders", Token)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(1, _service.TokensIssued);
        _time.Advance(TimeSpan.FromMinutes(54));
        await SucceedsAsync(host);
        Assert.Equal(1, _service.TokensIssued);
        _time.Advance(TimeSpan.FromMinutes(2));
        await SucceedsAsync(host);
        Assert.Equal(2, _service.TokensIssued);
    }

    [Theory]
    [InlineData("00:00:00", 2)]
    [InlineData("00:01:00", 1)]
    public async Task The_host_can_limit_or_disable_token_reuse(string reuse, int count)
    {
        _service.Client = ("portaqor", "secret-1");
        var host = Host(ServiceSignIn.ClientCredentials(), ("ClientId", "portaqor"), ("ClientSecret", "secret-1"),
            ("TokenUrl", _service.TokenUrl.AbsoluteUri), ("TokenReuse", reuse), ("TokenTimeout", "00:00:05"));
        await SucceedsAsync(host);
        await SucceedsAsync(host);
        Assert.Equal(count, _service.TokensIssued);
        _time.Advance(TimeSpan.FromMinutes(1));
        await SucceedsAsync(host);
        Assert.Equal(count + 1, _service.TokensIssued);
    }

    [Fact]
    public async Task Token_requests_have_their_own_deadline()
    {
        _receiver.Script.Next(Reply.Until(Task.Delay(Timeout.InfiniteTimeSpan, Token)));
        var host = Host(ServiceSignIn.ClientCredentials(), ("ClientId", "portaqor"), ("ClientSecret", "secret-1"),
            ("TokenUrl", _receiver.Url + "token"), ("TokenTimeout", "00:00:02"));
        var question = host.Client().GetAsync("orders", Token);
        await Eventually.TrueAsync(() => _receiver.Requests.Count == 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAsync<PortaqorException>(() => question.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(ErrorCode.Unavailable, error.Code);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task A_replaced_secret_is_used_for_the_next_token()
    {
        _service.Client = ("portaqor", "secret-1");
        var host = WithSecret();
        await SucceedsAsync(host);

        _service.Client = ("portaqor", "secret-2");
        host.Change(OutboundHost.Key + "ClientSecret", "secret-2");
        await SucceedsAsync(host);
        Assert.Equal(1, _service.TokensIssued);
        _time.Advance(TimeSpan.FromHours(1));

        await SucceedsAsync(host);
        Assert.Equal(2, _service.TokensIssued);
    }

    [Fact]
    public async Task A_replaced_key_is_used_for_the_next_call()
    {
        _service.ApiKey = ("X-Key", "key-1");
        var host = Host(ServiceSignIn.ApiKey("X-Key"), ("Key", "key-1"));
        await SucceedsAsync(host);

        _service.ApiKey = ("X-Key", "key-2");
        host.Change(OutboundHost.Key + "Key", "key-2");

        await SucceedsAsync(host);
    }

    [Theory]
    [InlineData("secret-1\r\nX-Other: value")]
    [InlineData("secret-1\0")]
    [InlineData("  ")]
    public async Task A_reloaded_key_must_still_be_one_header_value(string key)
    {
        var host = Host(ServiceSignIn.ApiKey("X-Key"), ("Key", "key-1"));
        host.Change(OutboundHost.Key + "Key", key);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client().GetAsync("orders", Token));

        Assert.DoesNotContain("secret-1", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_service.Requests);
        Assert.True(Assert.Single(host.Factory.Health()) is { Calls: 1, Failures: 1, LastFailure: not null, LastSuccess: null });
    }

    [Fact]
    public async Task A_registration_can_decline_to_resend_after_a_refused_token()
    {
        _service.Client = ("portaqor", "secret-1");
        var host = Host(ServiceSignIn.ClientCredentials(), ("ClientId", "portaqor"), ("ClientSecret", "secret-1"),
            ("TokenUrl", _service.TokenUrl.AbsoluteUri), ("RefreshOnUnauthorized", "false"));
        await SucceedsAsync(host);
        _service.RevokeTokens();
        using var refused = await host.Client().GetAsync("orders", Token);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(1, _service.TokensIssued);
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task A_token_that_the_service_has_forgotten_is_replaced_once()
    {
        _service.Client = ("portaqor", "secret-1");
        var host = WithSecret();
        await SucceedsAsync(host);
        _service.RevokeTokens();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => host.Client().GetAsync("orders", Token)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        // The calls whose old token was refused after the new one had arrived do not ask again.
        Assert.Equal(2, _service.TokensIssued);
        // A service that refuses everything gets the request twice and no more.
        _service.Script.Always(Reply.Status(401), request => request.Method == "POST" && request.Address == "/orders");
        using var refused = await host.Client().PostAsync("orders", new StringContent("1"), Token);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(2, _service.Requests.Count(request => request.Method == "POST"));
        // Staff see that the credential does not work any more.
        Assert.Equal(1, Assert.Single(host.Factory.Health()).Failures);
    }

    [Fact]
    public async Task A_refused_sign_in_is_a_failure_that_tells_no_secret()
    {
        _service.Client = ("portaqor", "another");
        var host = WithSecret();

        var error = await Assert.ThrowsAsync<PortaqorException>(() => host.Client().GetAsync("orders", Token));

        Assert.Equal(ErrorCode.Failed, error.Code);
        Assert.Contains("invalid_client", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-1", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_service.Requests);
        Assert.True(Assert.Single(host.Factory.Health()) is { Calls: 1, Failures: 1, LastFailure: not null, LastSuccess: null });
    }

    [Theory]
    [InlineData(500, "")]
    [InlineData(429, "")]
    public async Task A_token_address_that_does_not_work_means_unavailable(int status, string body)
    {
        _service.Client = ("portaqor", "secret-1");
        _service.Script.Always(Reply.Status(status, body), request => request.Address == "/oauth2/token");

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => WithSecret().Client().GetAsync("orders", Token))).Code);
    }

    [Theory]
    [InlineData(200, "no json")]
    [InlineData(200, "[]")]
    [InlineData(200, """{"access_token":5}""")]
    [InlineData(200, """{"access_token":"secret-1","access_token":"another"}""")]
    [InlineData(200, """{"access_token":"secret-1\r\nX-Other: value"}""")]
    [InlineData(200, """{"access_token":"   "}""")]
    [InlineData(400, """{"error":"secret-1"}""")]
    [InlineData(400, """{"error":"<script> secret-1"}""")]
    [InlineData(302, "")]
    public async Task An_unusable_token_answer_is_a_failure_that_repeats_nothing_of_it(int status, string body)
    {
        _service.Client = ("portaqor", "secret-1");
        _service.Script.Always(Reply.Status(status, body, headers: ("Location", _receiver.Url.AbsoluteUri)), request => request.Address == "/oauth2/token");

        var error = await Assert.ThrowsAsync<PortaqorException>(() => WithSecret().Client().GetAsync("orders", Token));

        Assert.Equal(ErrorCode.Failed, error.Code);
        Assert.DoesNotContain("script", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-1", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_receiver.Requests);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task The_token_address_is_checked_like_the_service()
    {
        var host = Host(
            ServiceSignIn.ClientCredentials(), ("ClientId", "portaqor"), ("ClientSecret", "secret-1"), ("TokenUrl", "https://10.0.0.1/token"));

        var error = await Assert.ThrowsAsync<PortaqorException>(() => host.Client().GetAsync("orders", Token));

        Assert.Equal(ErrorCode.Unavailable, error.Code);
        Assert.Contains("AllowedNetworks", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_certificate_signs_an_assertion()
    {
        var certificate = Certificate(TimeSpan.FromDays(200));
        _receiver.Script.Next(TokenAnswer("""{"access_token":"t-1","expires_in":3600}"""));
        var host = WithCertificate();

        (await host.Client().GetAsync("orders", Token)).Dispose();

        Assert.Equal("Bearer t-1", _receiver.Requests[1].Headers["Authorization"]);
        var form = HttpUtility.ParseQueryString(_receiver.Requests[0].Text);
        Assert.Equal(("client_credentials", "portaqor", "api://erp/.default", null), (form["grant_type"], form["client_id"], form["scope"], form["client_secret"]));
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", form["client_assertion_type"]);
        var assertion = new JsonWebToken(form["client_assertion"]);
        var checkedToken = await new JsonWebTokenHandler().ValidateTokenAsync(form["client_assertion"], new TokenValidationParameters
        {
            ValidAlgorithms = ["PS256"], ValidIssuer = "portaqor", ValidAudience = _receiver.Url + "token", IssuerSigningKey = new X509SecurityKey(certificate),
        });
        Assert.True(checkedToken.IsValid, checkedToken.Exception?.Message);
        Assert.Equal("portaqor", assertion.Subject);
        Assert.Equal(TimeSpan.FromMinutes(5), assertion.ValidTo - assertion.ValidFrom);
        Assert.True(Guid.TryParse(assertion.Id, out _));
        Assert.Equal(Base64UrlEncoder.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256)), assertion.GetHeaderValue<string>("x5t#S256"));
        Assert.Equal(Base64UrlEncoder.Encode(certificate.GetCertHash()), assertion.GetHeaderValue<string>("x5t"));
        Assert.Empty(host.Notices.Current);
    }

    [Fact]
    public async Task A_replaced_certificate_is_used_for_the_next_token()
    {
        Certificate(TimeSpan.FromDays(10));
        _receiver.Script.Always(TokenAnswer("""{"access_token":"t","expires_in":600}"""), request => request.Address == "/token");
        var host = WithCertificate();
        (await host.Client().GetAsync("orders", Token)).Dispose();
        Assert.Contains("ends on", Assert.Single(host.Notices.Current).Text, StringComparison.Ordinal);

        var next = Certificate(TimeSpan.FromDays(200));
        _time.Advance(TimeSpan.FromMinutes(10));
        (await host.Client().GetAsync("orders", Token)).Dispose();

        var assertion = new JsonWebToken(HttpUtility.ParseQueryString(_receiver.Requests.Last(request => request.Address == "/token").Text)["client_assertion"]);
        Assert.Equal(Base64UrlEncoder.Encode(next.GetCertHash()), assertion.GetHeaderValue<string>("x5t"));
        Assert.Empty(host.Notices.Current);
    }

    [Fact]
    public async Task A_missing_certificate_is_named_by_its_setting()
    {
        var error = await Assert.ThrowsAsync<PortaqorException>(() => WithCertificate().Client().GetAsync("orders", Token));

        Assert.Equal(ErrorCode.Failed, error.Code);
        Assert.Contains("Portaqor:Services:erp:Certificate", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_managed_identity_of_a_platform_gives_the_token()
    {
        var end = _time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        _receiver.Script.Next(TokenAnswer($$"""{"access_token":"t-1","expires_on":"{{end}}","resource":"api://erp","token_type":"Bearer"}"""));
        var host = Host(ServiceSignIn.ManagedIdentity(), ("Url", _receiver.Url.AbsoluteUri), ("Scope", "api://erp/.default"), ("ClientId", "own"));
        host.Change("IDENTITY_ENDPOINT", _receiver.Url + "msi/token");
        host.Change("IDENTITY_HEADER", "platform-secret");

        (await host.Client().GetAsync("orders", Token)).Dispose();
        (await host.Client().GetAsync("orders", Token)).Dispose();

        Assert.Equal(["/msi/token?api-version=2019-08-01&resource=api%3A%2F%2Ferp&client_id=own", "/orders", "/orders"], _receiver.Requests.Select(request => request.Address));
        Assert.Equal("platform-secret", _receiver.Requests[0].Headers["X-IDENTITY-HEADER"]);
        Assert.Equal("Bearer t-1", _receiver.Requests[2].Headers["Authorization"]);
    }

    [Fact]
    public async Task The_managed_identity_of_a_machine_gives_the_token()
    {
        _receiver.Script.Next(TokenAnswer("""{"access_token":"t-1","expires_in":"3600"}"""));
        var host = Host(ServiceSignIn.ManagedIdentity(), ("Url", _receiver.Url.AbsoluteUri), ("Scope", "https://erp.example.com"));
        host.Change("AZURE_POD_IDENTITY_AUTHORITY_HOST", _receiver.Url.AbsoluteUri);

        (await host.Client().GetAsync("orders", Token)).Dispose();

        Assert.Equal("/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Ferp.example.com", _receiver.Requests[0].Address);
        Assert.Equal("true", _receiver.Requests[0].Headers["Metadata"]);
        Assert.Equal("Bearer t-1", _receiver.Requests[1].Headers["Authorization"]);
    }

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("ClientCredentials")]
    [InlineData("ManagedIdentity")]
    [InlineData("None")]
    public async Task A_setting_chooses_the_sign_in(string signIn)
    {
        (string, string?)[] settings = signIn switch
        {
            "ApiKey" => [("Key", "key-1")],
            "ClientCredentials" => [("ClientId", "portaqor"), ("ClientSecret", "secret-1"), ("TokenUrl", _receiver.Url + "token")],
            "ManagedIdentity" => [("Scope", "https://erp.example.com/.default")],
            _ => [],
        };
        _receiver.Script.Always(TokenAnswer("""{"access_token":"t-1","expires_in":3600}"""), request => !request.Address.StartsWith("/orders", StringComparison.Ordinal));
        var host = Host(ServiceSignIn.FromSettings("X-Key"), [("Url", _receiver.Url.AbsoluteUri), ("SignIn", signIn), .. settings]);
        host.Change("IDENTITY_ENDPOINT", _receiver.Url + "msi/token");
        host.Change("IDENTITY_HEADER", "header-1");

        (await host.Client().GetAsync("orders", Token)).Dispose();

        var sent = _receiver.Requests[^1].Headers;
        Assert.Equal(
            signIn switch { "ApiKey" => ("key-1", null), "None" => (null, null), _ => ((string?)null, "Bearer t-1") },
            (sent.GetValueOrDefault("X-Key"), sent.GetValueOrDefault("Authorization")));
        Assert.Equal(signIn is "ApiKey" or "None" ? 1 : 2, _receiver.Requests.Count);
    }

    [Fact]
    public async Task The_setting_for_the_header_of_a_key_wins()
    {
        var host = Host(ServiceSignIn.FromSettings("X-Key"), ("Url", _receiver.Url.AbsoluteUri), ("SignIn", "ApiKey"), ("KeyHeader", "X-Other"), ("Key", "key-1"));

        (await host.Client().GetAsync("orders", Token)).Dispose();

        var sent = Assert.Single(_receiver.Requests).Headers;
        Assert.Equal(("key-1", null), (sent.GetValueOrDefault("X-Other"), sent.GetValueOrDefault("X-Key")));
    }

    private static Reply TokenAnswer(string json) => Reply.Status(200, json, "application/json");

    private static async Task SucceedsAsync(OutboundHost host)
    {
        using var response = await host.Client().GetAsync("orders", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private X509Certificate2 Certificate(TimeSpan lifetime)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=portaqor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow + lifetime);
        File.WriteAllText(Path.Combine(_folder, "client.pem"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(_folder, "client.key"), key.ExportPkcs8PrivateKeyPem());
        return certificate;
    }

    private OutboundHost WithSecret() => Host(
        ServiceSignIn.ClientCredentials(), ("ClientId", "portaqor"), ("ClientSecret", "secret-1"), ("TokenUrl", _service.TokenUrl.AbsoluteUri), ("MaxParallel", "100"));

    private OutboundHost WithCertificate() => Host(
        ServiceSignIn.ClientCredentials(), ("Url", _receiver.Url.AbsoluteUri), ("ClientId", "portaqor"), ("TokenUrl", _receiver.Url + "token"), ("Scope", "api://erp/.default"),
        ("Certificate:File", Path.Combine(_folder, "client.pem")), ("Certificate:KeyFile", Path.Combine(_folder, "client.key")));

    private OutboundHost Host(ServiceSignIn signIn, params (string, string?)[] settings)
    {
        var host = new OutboundHost(_service.Url, signIn, _time, settings: settings);
        _hosts.Add(host);
        return host;
    }
}
