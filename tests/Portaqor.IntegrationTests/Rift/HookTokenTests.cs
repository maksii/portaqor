using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Access tokens of calling systems, from an issuer that publishes its keys and from one that does not.</summary>
public sealed class HookTokenTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Audience = "api://portaqor";
    private const string Client = "10000000-0000-0000-0000-00000000000a";
    private const string Body = """{"number":"A-1","eventId":"e-1"}""";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Dictionary<string, RSA> _published = new() { ["k1"] = RSA.Create(2048) };
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-rift-").FullName;
    private FakeService _issuer = null!;

    private string Issuer => _issuer.Url.AbsoluteUri.TrimEnd('/');

    private int Questions => _issuer.Requests.Count(request => request.Address == "/keys");

    public async ValueTask InitializeAsync() => _issuer = (await FakeService.StartAsync())
        .On("GET", "/.well-known/openid-configuration", _ => new JsonObject { ["issuer"] = Issuer, ["jwks_uri"] = $"{Issuer}/keys" })
        .On("GET", "/keys", _ => new JsonObject { ["keys"] = new JsonArray([.. _published.Select(key => (JsonNode)Jwk(key.Key, key.Value))]) });

    public async ValueTask DisposeAsync()
    {
        await _issuer.DisposeAsync();
        foreach (var key in _published.Values) key.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task A_right_token_is_accepted_and_the_keys_are_asked_for_once()
    {
        await using var world = await StartAsync();

        foreach (var claim in (string[])["azp", "appid", "client_id"])
            Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create(claims => (claims["azp"], claims[claim]) = (null, Client)))).Status);

        Assert.Equal(1, Questions);
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task Opaque_client_and_tenant_names_are_case_sensitive_while_GUIDs_allow_either_case()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Callers:flow:ClientIds:1"] = "Client-A" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, Create(claims => claims["azp"] = "client-a"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, Create(claims => claims["tid"] = "Tenant-1"))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create(claims => claims["azp"] = "Client-A"))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create(claims => claims["azp"] = Client.ToUpperInvariant()))).Status);
    }

    [Fact]
    public async Task Every_wrong_token_is_refused()
    {
        await using var world = await StartAsync();
        using var other = RSA.Create(2048);
        var right = Create();
        var parts = right.Split('.');
        var none = $"{Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""")}.{parts[1]}.";
        // The public key as the secret of a symmetric signature
        var symmetric = new JsonWebTokenHandler().CreateToken(Descriptor(_ => { }, new SigningCredentials(new SymmetricSecurityKey(_published["k1"].ExportSubjectPublicKeyInfo()), "HS256")));

        Dictionary<string, string?> wrong = new()
        {
            ["other issuer"] = Create(claims => claims["iss"] = "https://evil.example.com"),
            ["issuer with a slash"] = Create(claims => claims["iss"] = Issuer + "/"),
            ["other audience"] = Create(claims => claims["aud"] = "api://other"),
            ["audience with a slash"] = Create(claims => claims["aud"] = Audience + "/"),
            ["no audience"] = Create(claims => claims["aud"] = null),
            ["other client"] = Create(claims => claims["azp"] = Guid.NewGuid().ToString()),
            ["no client"] = Create(claims => claims["azp"] = null),
            ["two clients"] = Create(claims => claims["appid"] = Guid.NewGuid().ToString()),
            ["expired"] = Create(claims => claims["exp"] = _time.GetUtcNow().AddMinutes(-2).ToUnixTimeSeconds()),
            ["no end"] = Create(claims => claims["exp"] = null),
            ["not yet"] = Create(claims => claims["nbf"] = _time.GetUtcNow().AddMinutes(2).ToUnixTimeSeconds()),
            ["zero lifetime"] = Create(claims => claims["exp"] = claims["nbf"]),
            ["ends before it begins"] = Create(claims =>
            {
                claims["nbf"] = _time.GetUtcNow().AddSeconds(10).ToUnixTimeSeconds();
                claims["exp"] = _time.GetUtcNow().AddSeconds(-10).ToUnixTimeSeconds();
            }),
            ["other tenant"] = Create(claims => claims["tid"] = Guid.NewGuid().ToString()),
            ["no tenant"] = Create(claims => claims["tid"] = null),
            ["other key"] = Create(key: other, keyId: "k1"),
            ["other algorithm"] = Create(algorithm: "PS256"),
            ["no signature"] = none,
            ["cut"] = $"{parts[0]}.{parts[1]}",
            ["changed"] = $"{parts[0]}.{parts[1][..^4]}AAAA.{parts[2]}",
            ["symmetric"] = symmetric,
            ["no token"] = "",
            ["text"] = "abc",
            ["long"] = new string('a', 9000),
        };

        foreach (var (name, token) in wrong) Assert.True((await SendAsync(world, token)).Status == HttpStatusCode.Unauthorized, name);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("flow", "order.changed", Body)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("flow", "order.changed", Body, ("Authorization", $"Bearer {right}"), ("Authorization", $"Bearer {right}"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("flow", "order.changed", Body, ("Authorization", $"Basic {right}"))).Status);
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, right)).Status);
        Assert.DoesNotContain(parts[2], world.Product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(world.Journal.Refusals, refusal => refusal.Detail!.Contains(parts[1], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_key_of_the_issuer_works_at_once_and_invented_ones_cause_no_flood()
    {
        await using var world = await StartAsync();
        using var stranger = RSA.Create(2048);
        await SendAsync(world, Create());
        _published["k2"] = RSA.Create(2048);

        // Not asked again within half a minute, whatever the token names
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, Create(key: stranger, keyId: "invented"))).Status);
        Assert.Equal(1, Questions);
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create(key: _published["k2"], keyId: "k2"))).Status);
        Assert.Equal(2, Questions);
        for (var count = 0; count < 5; count++) await SendAsync(world, Create(key: stranger, keyId: $"invented{count}"));
        Assert.Equal(2, Questions);
        // A token of another issuer never causes a question.
        _time.Advance(TimeSpan.FromSeconds(31));
        await SendAsync(world, Create(claims => claims["iss"] = "https://evil.example.com", stranger, "invented"));
        Assert.Equal(2, Questions);
    }

    [Fact]
    public async Task An_issuer_that_does_not_answer_means_503_until_its_keys_are_known()
    {
        _issuer.Script.Always(Reply.Status(500));
        await using var world = await StartAsync();

        var away = await SendAsync(world, Create());

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable"), (away.Status, away.Code));
        _issuer.Script.Clear();
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create())).Status);
        // Known keys survive an outage of the issuer, but not a whole day of it.
        _issuer.Script.Always(Reply.Status(500));
        _time.Advance(TimeSpan.FromHours(13));
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Create())).Status);
        _time.Advance(TimeSpan.FromHours(12));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(world, Create())).Status);
    }

    [Fact]
    public async Task An_issuer_that_calls_itself_differently_is_not_believed()
    {
        _issuer.On("GET", "/.well-known/openid-configuration", _ => new JsonObject { ["issuer"] = "https://other.example.com", ["jwks_uri"] = $"{Issuer}/keys" });
        await using var world = await StartAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendAsync(world, Create())).Status);
    }

    [Fact]
    public async Task Configured_keys_need_no_question_and_end_with_their_day()
    {
        using var second = RSA.Create(2048);
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        await File.WriteAllTextAsync(Path.Combine(_folder, "one.pem"), _published["k1"].ExportSubjectPublicKeyInfoPem(), RiftWorld.Token);
        await File.WriteAllTextAsync(Path.Combine(_folder, "two.pem"), second.ExportSubjectPublicKeyInfoPem(), RiftWorld.Token);
        await using var world = await StartAsync(new()
        {
            ["Portaqor:Callers:flow:Issuer"] = "urn:own-issuer",
            ["Portaqor:Callers:flow:PublicKeys:0"] = Path.Combine(_folder, "one.pem"),
            ["Portaqor:Callers:flow:PublicKeys:1:File"] = Path.Combine(_folder, "two.pem"),
            ["Portaqor:Callers:flow:PublicKeys:1:ExpiresOn"] = today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        });

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Own(_published["k1"]))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Own(second))).Status);
        _time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Own(_published["k1"]))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, Own(second))).Status);
        Assert.Empty(_issuer.Requests);

        string Own(RSA key) => Create(claims => claims["iss"] = "urn:own-issuer", key, null);
    }

    /// <summary>
    /// What Entra ID gives a person is refused, whatever the name of its host is: Microsoft's hosts, also those of external tenants, and an own
    /// domain of an external tenant, where only the version of the token tells it. Other issuers put "scp" into the tokens of programs as well.
    /// </summary>
    [Theory]
    [InlineData("https://login.microsoftonline.com/{tenant}/v2.0", "2.0", true)]
    [InlineData("https://{tenant}.ciamlogin.com/{tenant}/v2.0", "2.0", true)]
    [InlineData("https://contoso.ciamlogin.com/{tenant}/v2.0", null, true)]
    [InlineData("https://login.contoso.example/{tenant}/v2.0", "2.0", true)]
    [InlineData("https://id.example.com/oauth2/default", 1, false)]
    [InlineData("https://contoso.b2clogin.com/{tenant}/v2.0/", "1.0", false)]
    public async Task A_token_of_a_person_is_not_the_calling_system(string issuer, object? version, bool refused)
    {
        const string Tenant = "20000000-0000-0000-0000-00000000000b";
        issuer = issuer.Replace("{tenant}", Tenant, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(_folder, "one.pem"), _published["k1"].ExportSubjectPublicKeyInfoPem(), RiftWorld.Token);
        await using var world = await StartAsync(new()
        {
            ["Portaqor:Callers:flow:Issuer"] = issuer, ["Portaqor:Callers:flow:PublicKeys:0"] = Path.Combine(_folder, "one.pem"), ["Portaqor:Callers:flow:TenantId"] = Tenant,
        });
        string Token(bool scoped) => Create(claims => (claims["iss"], claims["tid"], claims["ver"], claims["scp"]) = (issuer, Tenant, version, scoped ? "access_as_user" : null), keyId: null);

        Assert.Equal(refused ? HttpStatusCode.Unauthorized : HttpStatusCode.Accepted, (await SendAsync(world, Token(scoped: true))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, Token(scoped: false))).Status);
    }

    [Theory]
    [InlineData("Issuer", "http://login.example.com")]
    [InlineData("Issuer", "login.example.com")]
    [InlineData("Issuer", "https://login.microsoftonline.com/common/v2.0")]
    [InlineData("PublicKeys", "missing.pem")]
    public async Task An_issuer_that_cannot_work_stops_the_start(string key, string value)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(new() { [$"Portaqor:Callers:flow:{key}"] = value, ["Portaqor:Callers:flow:TenantId"] = null }));

        Assert.Contains($"Portaqor:Callers:flow:{key}", error.ToString(), StringComparison.Ordinal);
    }

    private static JsonObject Jwk(string id, RSA key)
    {
        var parameters = key.ExportParameters(false);
        return new JsonObject { ["kty"] = "RSA", ["use"] = "sig", ["kid"] = id, ["n"] = Base64UrlEncoder.Encode(parameters.Modulus), ["e"] = Base64UrlEncoder.Encode(parameters.Exponent) };
    }

    private static Task<Answer> SendAsync(RiftWorld world, string? token) => world.SendAsync("flow", "order.changed", Body, ("Authorization", $"Bearer {token}"));

    private string Create(Action<Dictionary<string, object?>>? change = null, RSA? key = null, string? keyId = "k1", string algorithm = "RS256") =>
        new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(
            Descriptor(change ?? (_ => { }), new SigningCredentials(new RsaSecurityKey(key ?? _published["k1"]) { KeyId = keyId }, algorithm)));

    private SecurityTokenDescriptor Descriptor(Action<Dictionary<string, object?>> change, SigningCredentials credentials)
    {
        var now = _time.GetUtcNow();
        var claims = new Dictionary<string, object?>
        {
            ["iss"] = Issuer, ["aud"] = Audience, ["azp"] = Client, ["tid"] = "tenant-1", ["nbf"] = now.ToUnixTimeSeconds(), ["exp"] = now.AddHours(1).ToUnixTimeSeconds(), ["sub"] = "x",
        };
        change(claims);
        return new SecurityTokenDescriptor { Claims = claims.Where(claim => claim.Value is not null).ToDictionary(claim => claim.Key, claim => claim.Value!), SigningCredentials = credentials };
    }

    private Task<RiftWorld> StartAsync(Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>
        {
            ["Portaqor:Callers:flow:Issuer"] = Issuer, ["Portaqor:Callers:flow:Audience"] = Audience, ["Portaqor:Callers:flow:ClientIds:0"] = Client, ["Portaqor:Callers:flow:TenantId"] = "tenant-1",
        };
        foreach (var (key, value) in settings ?? []) all[key] = value;
        return RiftWorld.StartAsync(
            postgres, p => p.Caller("flow", CallerSignIn.OAuth()).Event<OrderChanged>("order.changed").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask), all, _time);
    }
}
