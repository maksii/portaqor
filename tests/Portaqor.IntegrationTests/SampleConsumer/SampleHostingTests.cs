using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;
using Sample.Hosting;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>What the host of the sample adds around Portaqor: encryption of the Data Protection keys, telemetry and the staff page.</summary>
[Collection(MirageGroup.Name)]
public sealed class SampleHostingTests(PostgresFixture postgres, MirageFixture mirage) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-keys-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task With_a_certificate_the_keys_in_PostgreSQL_are_encrypted()
    {
        var (certificate, key) = Certificate("protect");
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync(), new Dictionary<string, string?>
        {
            ["Sample:DataProtection:CertificateFile"] = certificate,
            ["Sample:DataProtection:KeyFile"] = key,
        });
        // A key is made when the first thing is protected: here the token of the second page of a list.
        for (var number = 0; number < 25; number++)
            Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.create", new { title = $"Case {number}", description = "" })).Outcome);
        var first = (await host.RunAsync("ada", "customers", "case.list", new { })).Json;
        var next = await host.RunAsync("ada", "customers", "case.list", new { page = first.GetProperty("nextToken").GetString() });
        Assert.True(next.Status == HttpStatusCode.OK, next.Text);

        await using var connection = new NpgsqlConnection(host.Database);
        await connection.OpenAsync(Token);
        var keys = new List<string>();
        await using (var command = new NpgsqlCommand("SELECT xml FROM portaqor.protection_key", connection))
        await using (var reader = await command.ExecuteReaderAsync(Token))
            while (await reader.ReadAsync(Token)) keys.Add(reader.GetString(0));

        Assert.NotEmpty(keys);
        Assert.All(keys, xml =>
        {
            Assert.Contains("encryptedSecret", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("<masterKey", xml, StringComparison.Ordinal);
        });
    }

    /// <summary>Instances share the keys, so every instance must be able to read what another wrote, also while the certificate is replaced.</summary>
    [Fact]
    public void Instances_with_the_same_certificate_read_the_keys_and_others_do_not()
    {
        var (first, firstKey) = Certificate("first");
        var (second, secondKey) = Certificate("second");
        var shared = Directory.CreateDirectory(Path.Combine(_folder, "ring")).FullName;
        var plain = Directory.CreateDirectory(Path.Combine(_folder, "plain")).FullName;

        // Without the setting the key is stored as it is.
        Protector(plain, []).Protect("secret");
        Assert.Contains("<masterKey", File.ReadAllText(Assert.Single(Directory.GetFiles(plain))), StringComparison.Ordinal);

        var written = Protector(shared, new() { ["CertificateFile"] = first, ["KeyFile"] = firstKey }).Protect("secret");
        Assert.DoesNotContain("<masterKey", File.ReadAllText(Assert.Single(Directory.GetFiles(shared))), StringComparison.Ordinal);

        Assert.Equal("secret", Protector(shared, new() { ["CertificateFile"] = first, ["KeyFile"] = firstKey }).Unprotect(written));
        Assert.Equal("secret", Protector(shared, new()
        {
            ["CertificateFile"] = second, ["KeyFile"] = secondKey, ["PreviousCertificateFile"] = first, ["PreviousKeyFile"] = firstKey,
        }).Unprotect(written));
        Assert.ThrowsAny<CryptographicException>(() => Protector(shared, new() { ["CertificateFile"] = second, ["KeyFile"] = secondKey }).Unprotect(written));
        Assert.ThrowsAny<CryptographicException>(() => Protector(shared, []).Unprotect(written));
    }

    [Fact]
    public async Task Traces_and_metrics_of_Portaqor_go_to_the_collector_without_tokens()
    {
        var received = new ConcurrentDictionary<string, List<byte[]>>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var collector = builder.Build();
        collector.MapPost("/v1/{signal}", async (string signal, HttpRequest request) =>
        {
            using var body = new MemoryStream();
            await request.Body.CopyToAsync(body);
            var list = received.GetOrAdd(signal, _ => []);
            lock (list) list.Add(body.ToArray());
            return Results.Ok();
        });
        await collector.StartAsync(Token);

        var environment = await mirage.EnvironmentAsync();
        await using var host = await SampleHost.StartAsync(postgres, environment, new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Urls.First(),
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_BSP_SCHEDULE_DELAY"] = "200",
            ["OTEL_BLRP_SCHEDULE_DELAY"] = "200",
            ["OTEL_METRIC_EXPORT_INTERVAL"] = "1000",
        });
        using var client = await host.Sites.ClientAsync(host.Url, "ada", "customers");
        using var response = await client.PostAsJsonAsync(new Uri("/v1/customers/operations/case.list", UriKind.Relative), new { }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Protocol buffers hold names as text, so the names can be found without reading the format.
        await Eventually.TrueAsync(() => Holds("traces", "case.list") && Holds("metrics", "portaqor"), TimeSpan.FromSeconds(30), "a trace of the operation and the metrics");
        // The text of a log entry as a person reads it, not its template: Application Insights shows what it gets.
        await Eventually.TrueAsync(() => Holds("logs", "Now listening on: http"), TimeSpan.FromSeconds(30), "a log entry with its values in the text");
        // The reference of a call, its site and its originator are in the scope of the log, not in the text of each entry. "ElapsedMs" is a name that
        // only the scope has.
        using var denied = await client.PostAsJsonAsync(new Uri("/v1/customers/operations/case.read", UriKind.Relative), new { id = Guid.NewGuid() }, Token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await Eventually.TrueAsync(() => Holds("logs", "ElapsedMs"), TimeSpan.FromSeconds(30), "a log entry with the scope of its call");
        await Eventually.TrueAsync(() => host.Output.Any(line => line.Contains("ElapsedMs:", StringComparison.Ordinal)), TimeSpan.FromSeconds(30), "the scope on the console");
        // The log of Portaqor shows a part of an address only, so the traces of ASP.NET Core do not carry it either.
        await Eventually.TrueAsync(() => Holds("traces", "http.request.method"), TimeSpan.FromSeconds(30), "a trace of the request");
        foreach (var address in (string[])["client.address", "network.peer.address"]) Assert.False(Holds("traces", address), $"{address} is in the traces");
        var token = client.DefaultRequestHeaders.Authorization!.Parameter!;
        foreach (var signal in received.Keys) Assert.False(Holds(signal, token), $"the token is in the {signal}");

        bool Holds(string signal, string text)
        {
            if (!received.TryGetValue(signal, out var list)) return false;
            var wanted = Encoding.UTF8.GetBytes(text);
            lock (list) return list.Any(body => body.AsSpan().IndexOf(wanted) >= 0);
        }
    }

    [Fact]
    public async Task The_staff_page_is_there_with_the_roles_of_the_solution()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var host = await SampleHost.StartAsync(postgres, environment);
        using var browser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { BaseAddress = host.Url };

        using var page = await browser.GetAsync(new Uri("/admin", UriKind.Relative), Token);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith("/admin/sign-in", page.Headers.Location!.AbsolutePath, StringComparison.Ordinal);

        // The sample sets no role IDs, so the staff page asks Dataverse for those of Portaqor's solution. The simulated organization has them.
        // Asked by ID: other tests add roles with these names to the shared organization, which give nobody a right.
        var roles = await host.RowsAsync("roles?$filter=roleid eq 118ea55b-5771-454f-9682-987143a58de5 or roleid eq 7531e048-3f20-4580-be41-81748def28d6&$select=roleid,name");
        Assert.Equal(
            ["Portaqor Admin 118ea55b-5771-454f-9682-987143a58de5", "Portaqor Viewer 7531e048-3f20-4580-be41-81748def28d6"],
            roles.Select(role => $"{role.GetProperty("name").GetString()} {role.GetProperty("roleid").GetString()}").Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>A deployment with one portal names it in <c>Portaqor:Site</c>, a larger one in <c>Portaqor:Sites</c>. Work without a page needs both.</summary>
    [Theory]
    [InlineData("main: customers", "Portaqor:Site:Name=customers", "Portaqor:Dataverse:Url=https://a.example")]
    [InlineData("contoso: customers", "Portaqor:Site:Name=customers", "Portaqor:Dataverse:Name=contoso")]
    [InlineData("main: customers partners, second (-second): field",
        "Portaqor:Environments:main:Primary=true", "Portaqor:Environments:second:Url=https://b.example", "Portaqor:Sites:customers:Environment=main",
        "Portaqor:Sites:partners:Environment=main", "Portaqor:Sites:field:Environment=second")]
    public void Work_without_a_page_is_registered_for_each_environment(string expected, params string[] settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.Select(entry => entry.Split('=', 2)).ToDictionary(pair => pair[0], pair => (string?)pair[1])).Build();

        var environments = SampleSites.Read(configuration);

        Assert.Equal(expected, string.Join(", ", environments.Select(environment =>
            $"{environment.Name}{(environment.Primary ? "" : $" ({environment.Suffix})")}: {string.Join(' ', environment.Sites)}")));
    }

    private static IDataProtector Protector(string keys, Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("Portaqor").PersistKeysToFileSystem(new DirectoryInfo(keys));
        services.ProtectKeys(new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(entry => $"Keys:{entry.Key}", entry => entry.Value)).Build().GetSection("Keys"));
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("sample");
    }

    private (string Certificate, string Key) Certificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        var (certificateFile, keyFile) = (Path.Combine(_folder, $"{name}.crt"), Path.Combine(_folder, $"{name}.key"));
        File.WriteAllText(certificateFile, certificate.ExportCertificatePem());
        File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        return (certificateFile, keyFile);
    }
}
