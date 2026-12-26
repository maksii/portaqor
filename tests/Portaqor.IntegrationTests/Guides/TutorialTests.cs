using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.IntegrationTests.Admin;
using Portaqor.IntegrationTests.Echo;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Guides;

/// <summary>
/// The calls of docs/guides/tutorial.md against the program and settings that its code blocks give, on the simulator: an operation, an access path,
/// a job, a webhook and a message. Only the addresses differ, because the simulator takes free ports here.
/// </summary>
[Collection(MirageGroup.Name)]
public sealed class TutorialTests(PostgresFixture postgres, MirageFixture mirage) : IAsyncLifetime
{
    private MirageEnvironment _environment = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _environment = await mirage.EnvironmentAsync();
        // The tutorial names the cases that a visitor sees. Another class can have left one behind.
        await _environment.ResetAsync();
    }

    public async ValueTask DisposeAsync() => await _environment.ResetAsync();

    [Fact]
    public async Task The_tutorial_works_as_written()
    {
        var folder = Directory.CreateTempSubdirectory("pq-tutorial-").FullName;
        try
        {
            var organization = _environment.Main;
            var portal = _environment.Portal("customers");
            var key = Path.Combine(folder, "customers.pem");
            await File.WriteAllTextAsync(key, await _environment.PublicKeyAsync("customers"), Token);
            var settings = new Dictionary<string, string?>
            {
                ["DOTNET_ENVIRONMENT"] = "Development",
                ["AZURE_POD_IDENTITY_AUTHORITY_HOST"] = organization.ManagedIdentity.GetLeftPart(UriPartial.Authority),
                ["ConnectionStrings:Portaqor"] = await postgres.CreateDatabaseAsync(),
                ["Portaqor:Dataverse:Url"] = organization.Dataverse.GetLeftPart(UriPartial.Authority),
                ["Portaqor:Site:WebsiteId"] = portal.WebsiteId.ToString("D"),
                ["Portaqor:Site:Issuer"] = portal.Issuer,
                ["Portaqor:Site:Origin"] = portal.Origin.GetLeftPart(UriPartial.Authority),
                ["Portaqor:Site:ClientId"] = portal.ClientId,
                ["Portaqor:Site:PublicKeys:0"] = key,
                ["Identities:Pages"] = organization.Identities["pages"].ToString("D"),
                ["Identities:Jobs"] = organization.Identities["jobs"].ToString("D"),
            };

            await DocExampleHost.RunAsync("Tutorial", "appsettings", settings, "upgrade");
            await using var host = await DocExampleHost.StartAsync("Tutorial", "appsettings", settings, [], ready: "/health/ready");
            using var ada = await ClientAsync(host.Url, "ada");
            using var petra = await ClientAsync(host.Url, "petra");

            // 3. An operation.
            var cases = (await PostAsync(ada, "operations/case.list", new { }))["items"]!.AsArray();
            Assert.Equal(["C-1001", "C-1002", "C-1007"], cases.Select(item => (string)item!["number"]!));
            Assert.Empty((await PostAsync(petra, "operations/case.list", new { }))["items"]!.AsArray());
            var id = (Guid)cases[0]!["id"]!;
            await PostAsync(ada, "operations/case.update", new { caseId = id, title = "Pump leaks" }, "tutorial-update-0001");
            var refused = await SendAsync(petra, "operations/case.update", new { caseId = id, title = "Mine" }, "tutorial-update-0002");
            Assert.Equal((HttpStatusCode.Forbidden, "denied"), (refused.Status, (string?)refused.Body["code"]));

            // 4. An access path.
            var desk = (await PostAsync(petra, "operations/desk.list", new { }))["items"]!.AsArray().Select(item => (string)item!["number"]!).ToList();
            Assert.Contains("C-1001", desk);
            Assert.Contains("C-1004", desk);
            Assert.DoesNotContain("C-1006", desk);
            Assert.NotEmpty((await PostAsync(petra, "explain/desk.list", new { }))["explanation"]!.AsArray());

            // 5. A job.
            var job = (Guid)(await PostAsync(ada, "jobs/case.report", new { }, "tutorial-report-0001", HttpStatusCode.Accepted))["id"]!;
            JsonNode state = null!;
            await Eventually.TrueAsync(async () => (string?)(state = await GetAsync(ada, $"jobs/{job}"))["state"] is not ("queued" or "running"), TimeSpan.FromSeconds(30), "the report");
            Assert.Equal(("succeeded", 3), ((string?)state["state"], (int)state["result"]!["cases"]!));

            // 6. A webhook and a message. Its step is registered as the tutorial does, for this host.
            await _environment.AddWebhookAsync(new Uri(host.Url, "/v1/hooks/dataverse/case-changed"), "smp_case");
            await using var stream = await PageStream.OpenAsync(ada, "customers", new { scopes = new[] { new { name = "case", key = id.ToString("D") } } });
            await stream.UntilAsync("ready");
            using var setup = _environment.Client("setup");
            using var patch = await setup.PatchAsync($"smp_cases({id:D})", new StringContent("""{"smp_title":"Changed by staff"}""", Encoding.UTF8, "application/json"), Token);
            Assert.True(patch.IsSuccessStatusCode, $"{(int)patch.StatusCode}: {await patch.Content.ReadAsStringAsync(Token)}");
            await stream.UntilAsync("message", TimeSpan.FromSeconds(30));
            var events = stream.Events.Where(received => received.Event != "ready").ToList();
            Assert.Contains(events, received => received.Event == "changed");
            Assert.Contains(events, received => received.Event == "message" && received.Data.Contains("Staff changed this case.", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task<HttpClient> ClientAsync(Uri url, string contact)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = url };
        client.DefaultRequestHeaders.Add("Origin", _environment.Portal("customers").Origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await _environment.TokenAsync(contact, "customers"));
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> SendAsync(HttpClient client, string address, object input, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/{address}") { Content = JsonContent.Create(input) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
    }

    private static async Task<JsonNode> PostAsync(HttpClient client, string address, object input, string? key = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var (status, body) = await SendAsync(client, address, input, key);
        Assert.True(status == expected, $"{address}: {(int)status} {body}");
        return body;
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string address)
    {
        using var response = await client.GetAsync($"/v1/customers/{address}", Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }
}
