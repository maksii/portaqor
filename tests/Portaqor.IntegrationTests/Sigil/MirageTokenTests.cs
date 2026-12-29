using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Sigil;

/// <summary>Tokens and keys of the simulated portals, which make them in their own way and not in that of these tests.</summary>
[Collection(MirageGroup.Name)]
public sealed class MirageTokenTests(PostgresFixture postgres, MirageFixture mirage) : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pq-mirage-keys-");
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _http.Dispose();
        _folder.Delete(recursive: true);
    }

    /// <summary>The site of the product belongs to a portal of Mirage. Its Dataverse is still the fake one, which knows the contact.</summary>
    private ProductOptions Options(MirageEnvironment environment, string portal, params string[] keys)
    {
        var site = environment.Portal(portal);
        var settings = new Dictionary<string, string?>
        {
            ["Portaqor:Sites:customers:Issuer"] = site.Issuer, ["Portaqor:Sites:customers:ClientId"] = site.ClientId, ["Portaqor:Limits:PerMinute"] = "10000",
            ["Portaqor:Sites:customers:Origin"] = site.Origin.GetLeftPart(UriPartial.Authority),
        };
        for (var i = 0; i < keys.Length; i++)
        {
            var file = Path.Combine(_folder.FullName, $"{Guid.NewGuid():N}.pem");
            File.WriteAllText(file, keys[i]);
            settings[$"Portaqor:Sites:customers:PublicKeys:{i}"] = file;
        }

        return new ProductOptions
        {
            Settings = settings,
            Prepare = made =>
            {
                foreach (var contact in environment.Organizations.Values.SelectMany(organization => organization.Contacts.Values).Distinct()) made.Dataverse.Add("contact", contact, new { fullname = "Someone" });
            },
        };
    }

    private static void Register(PortaqorBuilder p) =>
        p.Operation<None, string>("who").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((context, _, _) => Task.FromResult($"{context.Originator.ContactId:D}"));

    private async Task<string> AskAsync(Product product, string origin, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(product.Url, "/v1/customers/operations/who")) { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Portaqor-Client", "1.0.0");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        using var response = await _http.SendAsync(request, Token);
        var answer = await response.Content.ReadFromJsonAsync<JsonNode>(Token);
        return response.IsSuccessStatusCode ? (string)answer! : $"{(int)response.StatusCode} {answer!["code"]}";
    }

    [Fact]
    public async Task Only_what_the_portal_signed_is_accepted()
    {
        var environment = await mirage.EnvironmentAsync();
        var portal = environment.Portal("customers");
        var pem = await _http.GetStringAsync(portal.PublicKey, Token);
        await using var product = await Product.StartAsync(postgres, Register, Options(environment, "customers", pem));
        var origin = portal.Origin.GetLeftPart(UriPartial.Authority);
        var valid = await environment.TokenAsync("ada", "customers");
        Assert.Equal($"{environment.Main.Contacts["ada"]:D}", await AskAsync(product, origin, valid));
        // As on real sites, each portal of the organization signs with a key of its own.
        Assert.NotEqual(pem, await _http.GetStringAsync(environment.Portal("partners").PublicKey, Token));

        var parts = valid.Split('.');
        using var other = RSA.Create(2048);
        using var noClient = await environment.RequestTokenAsync("ada", "customers", new Dictionary<string, string> { ["client_id"] = "", ["response_type"] = "token", ["state"] = "s", ["nonce"] = "n" });
        const string OwnKey = """{"alg":"RS256","typ":"JWT","jku":"https://keys.example/set","x5u":"https://keys.example/certificate","kid":"1"}""";
        (string Name, string Token)[] forgeries =
        [
            ("broken signature", $"{parts[0]}.{parts[1]}.{(parts[2][0] == 'A' ? 'B' : 'A')}{parts[2][1..]}"),
            ("no signature", $"{parts[0]}.{parts[1]}."),
            ("other claims", $"{parts[0]}.{Encode(Decode(parts[1]).Replace($"{environment.Main.Contacts["ada"]:D}", $"{environment.Main.Contacts["bram"]:D}", StringComparison.OrdinalIgnoreCase))}.{parts[2]}"),
            ("alg none", $"{Encode("""{"alg":"none","typ":"JWT"}""")}.{parts[1]}."),
            ("the public key as a secret", Signed("""{"alg":"HS256","typ":"JWT"}""", data => HMACSHA256.HashData(Encoding.UTF8.GetBytes(pem), data))),
            ("foreign key", Signed("""{"alg":"RS256","typ":"JWT"}""", Rsa)),
            ("names its own key", Signed(OwnKey, Rsa)),
            ("no client", (await noClient.Content.ReadAsStringAsync(Token)).Trim()),
            ("another portal", await environment.TokenAsync("ada", "partners")),
            ("another organization", await environment.TokenAsync(environment.Organizations["second"].Contacts.Keys.First(), "field")),
        ];
        foreach (var (name, token) in forgeries)
        {
            Assert.True(token.Length > 0, name);
            var answer = await AskAsync(product, origin, token);
            Assert.True(answer == "401 sign_in", $"{name}: {answer}");
        }

        var written = product.Logs.ToString();
        // The parts that every token has in common are short and no secret.
        Assert.All(forgeries.Append(("valid", valid)).SelectMany(token => token.Item2.Split('.')).Where(part => part.Length > 100), part => Assert.DoesNotContain(part, written, StringComparison.Ordinal));

        string Signed(string header, Func<byte[], byte[]> sign)
        {
            var text = $"{Encode(header)}.{parts[1]}";
            return $"{text}.{Base64Url.EncodeToString(sign(Encoding.ASCII.GetBytes(text)))}";
        }

        byte[] Rsa(byte[] data) => other.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        static string Encode(string text) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
        static string Decode(string part) => Encoding.UTF8.GetString(Base64Url.DecodeFromChars(part));
    }

    /// <summary>The documented order: pin the new key beside the old one, replace the certificate of the portal, then remove the old key.</summary>
    [Fact]
    public async Task Nobody_is_refused_while_a_certificate_is_replaced()
    {
        var environment = await mirage.EnvironmentAsync();
        var portal = environment.Portal("field");
        var origin = portal.Origin.GetLeftPart(UriPartial.Authority);
        var contact = environment.Organizations["second"].Contacts.Keys.First();
        var (a, b) = (portal.PublicKeys!["a"], portal.PublicKeys["b"]);
        await environment.UseSigningKeyAsync("field", "a");
        await using var old = await Product.StartAsync(postgres, Register, Options(environment, "field", a));
        try
        {
            var current = old;
            var answers = new ConcurrentQueue<string>();
            using var end = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var calling = Task.Run(async () =>
            {
                while (!end.IsCancellationRequested)
                {
                    answers.Enqueue(await AskAsync(Volatile.Read(ref current), origin, await environment.TokenAsync(contact, "field")));
                    await Task.Delay(100, CancellationToken.None);
                }
            }, Token);
            var signedByOld = await environment.TokenAsync(contact, "field");

            await using var both = await old.StartAnotherAsync(Options(environment, "field", a, b));
            Volatile.Write(ref current, both);
            await AnsweredAsync(3);
            await environment.UseSigningKeyAsync("field", "b");
            await AnsweredAsync(3);
            // A token from before the change is still good for its 15 minutes.
            var expectedContact = $"{environment.Organizations["second"].Contacts[contact]:D}";
            Assert.Equal(expectedContact, await AskAsync(both, origin, signedByOld));
            await using var renewed = await old.StartAnotherAsync(Options(environment, "field", b));
            Volatile.Write(ref current, renewed);
            await AnsweredAsync(3);
            await end.CancelAsync();
            await calling;

            Assert.Equal([expectedContact], answers.Distinct());
            Assert.Equal("401 sign_in", await AskAsync(renewed, origin, signedByOld));

            // An instance that has only the old key refuses the new tokens, and staff learn why when it looks at the portal.
            Assert.Equal("401 sign_in", await AskAsync(old, origin, await environment.TokenAsync(contact, "field")));
            await using var forgotten = await old.StartAnotherAsync(Options(environment, "field", a));
            await Eventually.TrueAsync(() => Notice(forgotten) is not null);
            Assert.Contains("publishes a key that is not pinned", Notice(forgotten), StringComparison.Ordinal);
            Assert.Null(Notice(renewed));

            async Task AnsweredAsync(int count)
            {
                var target = answers.Count + count;
                await Eventually.TrueAsync(() => answers.Count >= target || calling.IsCompleted);
            }
        }
        finally
        {
            await environment.UseSigningKeyAsync("field", "a");
        }

        // The other notices about keys, such as a pinned key without an end date, are the same everywhere here.
        static string? Notice(Product product) =>
            product.Services.GetRequiredService<Notices>().Current.Where(notice => notice.Source == "keys/customers").Select(notice => notice.Text)
                .FirstOrDefault(text => text.Contains("portal publishes", StringComparison.Ordinal));
    }
}
