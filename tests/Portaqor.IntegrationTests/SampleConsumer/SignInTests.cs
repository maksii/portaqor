using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;
using Sample.Hosting;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>
/// The sign-in of the sample with each of the three ways, against the identity endpoints of Mirage. Each token is given to Dataverse, and the application
/// user that it answers for is the one that was asked: each organization and each purpose has its own credential.
/// </summary>
[Collection(MirageGroup.Name)]
public sealed class SignInTests(MirageFixture mirage) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-signin-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Managed_identity_has_one_credential_for_each_organization_and_purpose()
    {
        var environment = await mirage.EnvironmentAsync();
        var settings = new Dictionary<string, string?> { ["Method"] = "ManagedIdentity" };
        foreach (var (name, organization) in environment.Organizations)
        {
            settings[$"Environments:{name}:IdentityEndpoint"] = organization.Dataverse.GetLeftPart(UriPartial.Authority);
            settings[$"Environments:{name}:Pages:ClientId"] = organization.Identities["pages"].ToString("D");
            settings[$"Environments:{name}:Jobs:ClientId"] = organization.Identities["jobs"].ToString("D");
        }

        var signIn = SignIn(settings);
        var users = new List<Guid>();
        foreach (var (name, organization) in environment.Organizations)
        {
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
                users.Add(await AssertSignedInAsync(environment, signIn, name, purpose, organization.Identities[purpose is DataversePurpose.Pages ? "pages" : "jobs"]));
        }

        Assert.Equal(users.Count, users.Distinct().Count());
    }

    [Fact]
    public async Task A_certificate_from_a_mounted_file_signs_in_over_TLS()
    {
        var environment = await mirage.EnvironmentAsync();
        var settings = await CommonAsync(environment, "Certificate");
        foreach (var (name, organization) in environment.Organizations)
        {
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
            {
                var application = await ApplicationAsync(environment, name, $"certificate {purpose}");
                // Certificate and key in two files for pages, in one file for jobs: both work.
                var (certificateFile, keyFile, certificatePem) = WriteCertificate($"{name}-{purpose}", oneFile: purpose is DataversePurpose.Jobs);
                await AdminAsync(environment, name, $"/dataverse/applications/{application:D}/certificates", new { certificatePem });
                var path = $"Environments:{name}:{purpose}";
                (settings[$"{path}:ClientId"], settings[$"{path}:CertificateFile"], settings[$"{path}:KeyFile"]) = (application.ToString("D"), certificateFile, keyFile);
            }
        }

        await AssertEveryOneSignsInOverTlsAsync(environment, settings);
    }

    [Fact]
    public async Task A_federated_identity_signs_in_over_TLS_with_the_token_file()
    {
        var environment = await mirage.EnvironmentAsync();
        var settings = await CommonAsync(environment, "FederatedIdentity");
        // As a Kubernetes cluster that another identity provider trusts: it writes a token into a file.
        using var key = RSA.Create(2048);
        const string Issuer = "https://issuer.sample.test/", Subject = "system:serviceaccount:sample:portaqor";
        var publicKey = key.ExportParameters(false);
        var jwks = new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "sample", n = Base64UrlEncoder.Encode(publicKey.Modulus), e = Base64UrlEncoder.Encode(publicKey.Exponent) } } };
        foreach (var (name, _) in environment.Organizations)
        {
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
            {
                var application = await ApplicationAsync(environment, name, $"federated {purpose}");
                await AdminAsync(environment, name, $"/dataverse/applications/{application:D}/federated-credentials", new { issuer = Issuer, subject = Subject, jwks });
                // Mirage takes each token once, so each credential reads its own file. Microsoft's authority takes the same one again.
                var file = Path.Combine(_folder, $"{name}-{purpose}.token");
                await File.WriteAllTextAsync(file, FederatedToken(key, Issuer, Subject), Token);
                (settings[$"Environments:{name}:{purpose}:ClientId"], settings[$"Environments:{name}:{purpose}:TokenFile"]) = (application.ToString("D"), file);
            }
        }

        await AssertEveryOneSignsInOverTlsAsync(environment, settings);
    }

    [Theory]
    [InlineData("", "Method")]
    [InlineData("Password", "Method")]
    [InlineData("Certificate", "Jobs:CertificateFile")]
    [InlineData("FederatedIdentity", "Jobs:ClientId")]
    public async Task A_wrong_setting_is_named(string method, string setting)
    {
        var signIn = SignIn(new()
        {
            ["Method"] = method.Length == 0 ? null : method, ["TenantId"] = Guid.NewGuid().ToString(), ["TokenFile"] = "none",
            ["Jobs:ClientId"] = method == "FederatedIdentity" ? null : Guid.NewGuid().ToString(),
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => signIn.TokenAsync(new DataverseTokenRequest("main", new Uri("https://dataverse.sample.test"), DataversePurpose.Jobs), Token));

        Assert.Contains($"Sample:SignIn:{setting}", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The authority of Mirage gives tokens only for the TLS address of Dataverse, as Microsoft's gives them for the address of the organization.
    /// </summary>
    private static async Task AssertEveryOneSignsInOverTlsAsync(MirageEnvironment environment, Dictionary<string, string?> settings)
    {
        var signIn = SignIn(settings);
        foreach (var (name, organization) in environment.Organizations)
        {
            var secure = new Uri(organization.StaffAuthority.GetLeftPart(UriPartial.Authority));
            using var trusted = Trusting(settings[$"Environments:{name}:AuthorityCertificate"]!);
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
                await AssertSignedInAsync(environment, signIn, name, purpose, Guid.Parse(settings[$"Environments:{name}:{purpose}:ClientId"]!), secure, trusted);
        }
    }

    private static SocketsHttpHandler Trusting(string authority)
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile(authority));
        return new SocketsHttpHandler { UseProxy = false, SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy } };
    }

    private static DataverseSignIn SignIn(Dictionary<string, string?> settings) => new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    /// <summary>The settings of the two ways that go to the authority over TLS, for every organization.</summary>
    private async Task<Dictionary<string, string?>> CommonAsync(MirageEnvironment environment, string method)
    {
        var settings = new Dictionary<string, string?> { ["Method"] = method };
        using var http = new HttpClient();
        foreach (var (name, organization) in environment.Organizations)
        {
            var authority = Path.Combine(_folder, $"{name}-authority.pem");
            await File.WriteAllTextAsync(authority, await http.GetStringAsync(organization.CertificateAuthority, Token), Token);
            settings[$"Environments:{name}:TenantId"] = organization.TenantId.ToString("D");
            settings[$"Environments:{name}:AuthorityHost"] = organization.StaffAuthority.GetLeftPart(UriPartial.Authority);
            settings[$"Environments:{name}:AuthorityCertificate"] = authority;
        }

        return settings;
    }

    private (string CertificateFile, string? KeyFile, string CertificatePem) WriteCertificate(string name, bool oneFile)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN=portaqor-{name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var (certificateFile, keyFile) = (Path.Combine(_folder, $"{name}.crt"), Path.Combine(_folder, $"{name}.key"));
        var pem = certificate.ExportCertificatePem();
        File.WriteAllText(certificateFile, oneFile ? pem + "\n" + key.ExportPkcs8PrivateKeyPem() : pem);
        if (!oneFile) File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        return (certificateFile, oneFile ? null : keyFile, pem);
    }

    private static string FederatedToken(RSA key, string issuer, string subject) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = issuer, Audience = "api://AzureADTokenExchange", Claims = new Dictionary<string, object> { ["sub"] = subject, ["jti"] = Guid.NewGuid().ToString() },
        IssuedAt = DateTime.UtcNow, NotBefore = DateTime.UtcNow.AddMinutes(-1), Expires = DateTime.UtcNow.AddMinutes(20),
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = "sample" }, SecurityAlgorithms.RsaSha256),
    });

    private static readonly string[] Roles = ["Portaqor Service", "Sample Business"];

    /// <summary>The application that signs in, with the security roles that Portaqor and the sample need.</summary>
    private static async Task<Guid> ApplicationAsync(MirageEnvironment environment, string organization, string name)
    {
        var id = Guid.NewGuid();
        await AdminAsync(environment, organization, "/dataverse/applications",
            new { appId = id, displayName = $"Sample sign-in {name} {id:N}", roles = Roles });
        return id;
    }

    /// <summary>A call to the administration of Mirage, through one portal of the organization.</summary>
    private static async Task AdminAsync(MirageEnvironment environment, string organization, string path, object body)
    {
        using var http = new HttpClient();
        var api = new Uri(environment.Organizations[organization].Portals.Values.First().Origin, "/_sim/api");
        var csrf = (string)(await http.GetFromJsonAsync<JsonObject>($"{api}/status", Token))!["csrf"]!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{api}{path}") { Content = JsonContent.Create(body) };
        request.Headers.Add("x-sim-csrf", csrf);
        using var response = await http.SendAsync(request, Token);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Token)}");
    }

    /// <summary>Asks Dataverse who the token is, and returns that user.</summary>
    private static async Task<Guid> AssertSignedInAsync(
        MirageEnvironment environment, DataverseSignIn signIn, string organization, DataversePurpose purpose, Guid clientId, Uri? address = null, HttpMessageHandler? handler = null)
    {
        address ??= environment.Organizations[organization].Dataverse;
        var token = await signIn.TokenAsync(new DataverseTokenRequest(organization, new Uri(address.GetLeftPart(UriPartial.Authority)), purpose), Token);
        Assert.InRange(token.ExpiresOn, DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow.AddDays(2));

        using var http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { BaseAddress = new Uri(address, "/api/data/v9.2/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        var who = await http.GetFromJsonAsync<JsonObject>("WhoAmI", Token);
        var user = Guid.Parse((string)who!["UserId"]!);
        var row = await http.GetFromJsonAsync<JsonObject>($"systemusers({user:D})?$select=applicationid", Token);
        Assert.Equal(clientId, Guid.Parse((string)row!["applicationid"]!));
        return user;
    }
}
