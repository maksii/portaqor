using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>
/// The sample host as its own process, with the whole environment of <c>samples/environment</c>: four portals on two Dataverse organizations. It gets its
/// settings as a deployment would, and the access paths come from its own <c>appsettings.json</c>.
/// </summary>
internal sealed class SampleHost : IAsyncDisposable
{
    public const string ErpKey = "invented-erp-key-for-the-fake-system";
    public const string WebhookKey = "invented-webhook-key-for-tests-only";
    public const string ErpSecret = "whsec_aW52ZW50ZWQtaW5ib3VuZC1lcnAtc2VjcmV0LWZvci10ZXN0cw==";

    private static readonly string[] Portals = ["customers", "partners", "suppliers", "field"];

    private ProductProcess _process = null!;

    private SampleHost(MirageEnvironment mirage, string database, string folder)
    {
        Mirage = mirage;
        Sites = new MirageSites(mirage, Portals);
        Database = database;
        Folder = folder;
    }

    public MirageEnvironment Mirage { get; }

    public MirageSites Sites { get; }

    /// <summary>The connection string of its PostgreSQL.</summary>
    public string Database { get; }

    /// <summary>A folder of this host, for keys and files.</summary>
    public string Folder { get; }

    public Uri Url => _process.Url;

    public IReadOnlyList<string> Output => _process.Output;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Assembly => Repository.PathOf(
        "samples", "Sample.Host", "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, new DirectoryInfo(AppContext.BaseDirectory).Name, "Sample.Host.dll");

    /// <summary>Restores the environment, checks the settings with the command <c>check</c> and starts the host at the address that the pages call.</summary>
    /// <param name="settings">Added last, so they win. <c>{folder}</c> in a value stands for <see cref="Folder"/>.</param>
    public static async Task<SampleHost> StartAsync(PostgresFixture postgres, MirageEnvironment mirage, IReadOnlyDictionary<string, string?>? settings = null)
    {
        await mirage.ResetAsync();
        var host = new SampleHost(mirage, await Schema.CreateDatabaseAsync(postgres), Directory.CreateTempSubdirectory("pq-sample-").FullName);
        await host.Sites.WriteKeysAsync(host.Folder);
        var all = host.Settings();
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) all[key] = value?.Replace("{folder}", host.Folder, StringComparison.Ordinal);

        await using (var check = await ProductProcess.StartAsync(Assembly, all, ["check"], ready: null, name: "sample check", port: FreePort.Next()))
        {
            var code = await check.WaitForExitAsync(TimeSpan.FromSeconds(120));
            Assert.True(code == 0, $"check ended with {code}:\n{string.Join('\n', check.Output)}");
        }

        host._process = await ProductProcess.StartAsync(Assembly, all, name: "sample", port: mirage.Backend.Port, within: TimeSpan.FromSeconds(120));
        return host;
    }

    private Dictionary<string, string?> Settings()
    {
        var settings = Sites.Settings(Folder);
        var backend = Mirage.Backend.GetLeftPart(UriPartial.Authority);
        var main = Mirage.Organizations["main"];
        var hash = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(WebhookKey)))}";
        foreach (var (key, value) in new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ASPNETCORE_CONTENTROOT"] = Repository.PathOf("samples", "Sample.Host"),
            ["ConnectionStrings:Portaqor"] = Database,
            ["Portaqor:Proxy:None"] = "true",
            ["Sample:SignIn:Method"] = "ManagedIdentity",
            ["Sample:FakeErp:Enabled"] = "true",
            ["Portaqor:Services:erp:Url"] = $"{backend}/fake-erp/",
            ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8",
            ["Portaqor:Services:erp:Key"] = ErpKey,
            ["Portaqor:WebhookEndpoints:erp:Url"] = $"{backend}/fake-erp/webhooks",
            ["Portaqor:WebhookEndpoints:erp:AllowedNetworks:0"] = "127.0.0.0/8",
            ["Portaqor:WebhookEndpoints:erp:Types:0"] = "case.changed",
            ["Portaqor:WebhookEndpoints:erp:Secrets:0"] = "whsec_aW52ZW50ZWQtZXJwLXdlYmhvb2stc2VjcmV0LTMyLWJ5dGVzIQ==",
            ["Portaqor:Callers:dataverse:KeyHashes:0"] = hash,
            ["Portaqor:Callers:dataverse-second:KeyHashes:0"] = hash,
            ["Portaqor:Callers:erp:Secrets:0"] = ErpSecret,
            ["Portaqor:Admin:TenantId"] = main.TenantId.ToString("D"),
            ["Portaqor:Admin:ClientId"] = "a9900000-0000-4000-8000-000000000010",
            ["Portaqor:Admin:ClientSecret"] = "invented-admin-secret",
            ["Portaqor:Admin:Authority"] = main.StaffAuthority.ToString(),
            ["Portaqor:Admin:PublicUrl"] = backend,
        }) settings[key] = value;

        foreach (var (name, organization) in Mirage.Organizations)
        {
            var path = $"Sample:SignIn:Environments:{name}";
            settings[$"{path}:IdentityEndpoint"] = organization.Dataverse.GetLeftPart(UriPartial.Authority);
            settings[$"{path}:Pages:ClientId"] = organization.Identities["pages"].ToString("D");
            settings[$"{path}:Jobs:ClientId"] = organization.Identities["jobs"].ToString("D");
        }

        return settings;
    }

    /// <summary>A call of an operation as the page of a contact makes it. Without a contact it is a visitor.</summary>
    public async Task<Answer> RunAsync(string? contact, string portal, string operation, object input)
    {
        using var client = await Sites.ClientAsync(Url, contact, portal);
        client.DefaultRequestHeaders.Add("Idempotency-Key", Key(contact));
        using var response = await client.PostAsJsonAsync(new Uri($"/v1/{portal}/operations/{operation}", UriKind.Relative), input, Token);
        return await Answer.ReadAsync(response);
    }

    /// <summary>Starts a job, with a file when there is one.</summary>
    /// <param name="key">The idempotency key, which a visitor needs again to read the job.</param>
    public async Task<Answer> StartJobAsync(string? contact, string portal, string job, object input, (string Name, byte[] Content)? file = null, string? key = null)
    {
        using var client = await Sites.ClientAsync(Url, contact, portal);
        client.DefaultRequestHeaders.Add("Idempotency-Key", key ?? Key(contact));
        using HttpContent content = file is { } attached ? Form(input, attached.Name, attached.Content) : JsonContent.Create(input);
        using var response = await client.PostAsync(new Uri($"/v1/{portal}/jobs/{job}", UriKind.Relative), content, Token);
        return await Answer.ReadAsync(response);
    }

    public async Task<Answer> JobAsync(string? contact, string portal, string id, string? visitorKey = null)
    {
        using var client = await Sites.ClientAsync(Url, contact, portal);
        if (visitorKey is not null) client.DefaultRequestHeaders.Add("Portaqor-Job-Key", visitorKey);
        using var response = await client.GetAsync(new Uri($"/v1/{portal}/jobs/{id}", UriKind.Relative), Token);
        return await Answer.ReadAsync(response);
    }

    /// <summary>Waits until a job is in one of these states, and returns it.</summary>
    public async Task<JsonElement> WaitForJobAsync(string? contact, string portal, string id, string[] states, string? visitorKey = null) =>
        await PollJobAsync(contact, portal, id, job => states.Contains(job.GetProperty("state").GetString()), $"to be {string.Join(" or ", states)}", visitorKey);

    /// <summary>Reads a job until it passes a check. Twice a second, because a contact may ask only so often.</summary>
    public async Task<JsonElement> PollJobAsync(string? contact, string portal, string id, Func<JsonElement, bool> check, string what, string? visitorKey = null)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var answer = await JobAsync(contact, portal, id, visitorKey);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Text);
            if (check(answer.Json)) return answer.Json;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(90), $"Waited in vain for job {id} {what}: {answer.Text}");
            await Task.Delay(500, Token);
        }
    }

    public async Task SendInputAsync(string contact, string portal, string id, object value)
    {
        var answer = await InputAsync(contact, portal, id, value);
        Assert.True(answer.Status == HttpStatusCode.Accepted, answer.Text);
    }

    /// <summary>The input of an approval, as the page of a contact sends it, whatever the answer is.</summary>
    public async Task<Answer> InputAsync(string contact, string portal, string id, object value)
    {
        using var client = await Sites.ClientAsync(Url, contact, portal);
        client.DefaultRequestHeaders.Add("Idempotency-Key", Key(contact));
        using var response = await client.PostAsJsonAsync(new Uri($"/v1/{portal}/jobs/{id}/input", UriKind.Relative), new { name = "approval", value }, Token);
        return await Answer.ReadAsync(response);
    }

    /// <summary>A visitor chooses 32 random bytes. A contact's key may be shorter.</summary>
    public static string Key(string? contact) => contact is null ? Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)) : Guid.NewGuid().ToString("N");

    /// <summary>What the fake ERP system of the host has received.</summary>
    public async Task<string[]> ErpReceivedAsync()
    {
        using var client = new HttpClient { BaseAddress = Url };
        client.DefaultRequestHeaders.Add("x-api-key", ErpKey);
        return (await client.GetFromJsonAsync<string[]>(new Uri("/fake-erp/received", UriKind.Relative), Token))!;
    }

    /// <summary>Rows of Dataverse, read by the setup user.</summary>
    public async Task<List<JsonElement>> RowsAsync(string query, string organization = "main")
    {
        using var client = Mirage.Client("setup", organization);
        var answer = await client.GetFromJsonAsync<JsonElement>(new Uri(query, UriKind.Relative), Token);
        return [.. answer.GetProperty("value").EnumerateArray()];
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is not null) await _process.DisposeAsync();
        Directory.Delete(Folder, recursive: true);
    }

    private static MultipartFormDataContent Form(object input, string name, byte[] content)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var json = new StringContent(JsonSerializer.Serialize(input, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        return new MultipartFormDataContent { { json, "input" }, { file, "file", name } };
    }

    internal sealed record Answer(HttpStatusCode Status, string Text)
    {
        public JsonElement Json => JsonElement.Parse(Text);

        /// <summary>The status, and the error code when there is one.</summary>
        public string Outcome => Status is HttpStatusCode.OK or HttpStatusCode.Accepted ? $"{(int)Status}" : $"{(int)Status} {Json.GetProperty("code").GetString()}";

        public static async Task<Answer> ReadAsync(HttpResponseMessage response) => new(response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }
}
