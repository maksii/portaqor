using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Portaqor.IntegrationTests.Echo;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Guides;

/// <summary>
/// The program and settings from docs/contracts.md run with registrations compiled from the document or a guide,
/// on a fake Dataverse that has its tables. Only addresses, identities and secrets are set by the test.
/// </summary>
public sealed class DocExampleRunTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly FakeDataverse _dataverse = new("main");
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-docs-").FullName;
    private FakePortal _portal = null!;
    private FakeService _service = null!;
    private FakeReceiver _receiver = null!;
    private PowerPagesSite _site = null!;
    private Guid _ada, _case, _order, _draft;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _owned.Add(await _dataverse.StartAsync());
        _owned.Add(_portal = await new FakePortal().StartAsync());
        _owned.Add(_service = await FakeService.StartAsync());
        _owned.Add(_receiver = await FakeReceiver.StartAsync());
        _service.Client = ("portaqor", "invented-secret");
        _service.On("POST", "/orders", _ => new JsonObject());
        AddWorld();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned)) await owned.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private void AddWorld()
    {
        var d = _dataverse;
        d.Table("smp_Case", t => t.Text("smp_Number", 20).Text("smp_Postcode", 12).Memo("smp_CloseReason")
            .Boolean("smp_Urgent").Lookup("smp_ParentCaseId", "smp_case", "smp_case_parent")
            .Lookup("smp_AccountId", "account", "smp_account_smp_case").Lookup("smp_ContactId", "contact", "smp_contact_smp_case")
            .Lookup("smp_RequestedById", "contact", "smp_contact_smp_case_requestedby").Lookup("smp_LastChangedById", "contact", "smp_contact_smp_case_lastchangedby")
            .Notes("smp_case_Annotations"), name: "smp_Title");
        d.Table("smp_Comment", t => t.Memo("smp_Text").Lookup("smp_CaseId", "smp_case", "smp_case_smp_comment"), name: "smp_Name");
        d.Table("smp_Contract", t => t.Text("smp_Number", 20), name: "smp_Name");
        d.Table("smp_Order", t => t.Choice("smp_Status", (1, "Open"), (2, "Shipped"), (3, "Closed")).DateTime("smp_ShippedOn").DateOnly("smp_PaidOn").ChangeTracking(), name: "smp_Number");
        d.Table("smp_Import", t => t.Text("smp_ExternalId", 100), name: "smp_Name", organizationOwned: true);
        d.Table("smp_Draft", _ => { }, name: "smp_Name");
        d.Table("smp_Tracking", _ => { }, name: "smp_Name");
        d.Table("smp_Access", t => t.Lookup("smp_GranteeContactId", "contact", "smp_contact_smp_access").Lookup("smp_ScopeAccountId", "account", "smp_account_smp_access")
            .Choice("smp_Role", (1, "Viewer"), (2, "Manager"), (3, "Admin")).DateTime("smp_ValidFrom").DateTime("smp_ValidUntil"), name: "smp_Name");

        var account = d.Add("account", new { name = "Fernhollow North" });
        _ada = d.Add("contact", new { firstname = "Ada", lastname = "Lindqvist", parentcustomerid = new Reference("account", account) });
        _case = d.Add("smp_case", new { smp_title = "Pump does not start", smp_number = "C-1001", smp_accountid = account, smp_contactid = _ada });
        _order = d.Add("smp_order", new { smp_number = "SO-1001", smp_status = 1 });
        // Changed 200 days ago, as the server saw it.
        d.Time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(-200));
        _draft = d.Add("smp_draft", new { smp_name = "Old draft" });
        d.Time = TimeProvider.System;

        _site = d.Site("customers", DataModel.Standard);
        var manager = _site.Role("Case manager");
        _site.Assign(_ada, manager);
        Guid[] roles = [manager];
        _site.Permission("Own cases", "smp_case", Scope.Contact, Rights.All, roles, "smp_contact_smp_case");
        _site.Permission("Notes of cases", "annotation", Scope.Global, Rights.All, roles);
        _site.Permission("Comments", "smp_comment", Scope.Global, Rights.All, roles);
        _site.Permission("Orders", "smp_order", Scope.Global, Rights.All, roles);
        _site.Permission("Imports", "smp_import", Scope.Global, Rights.All, roles);
        _site.Permission("Accounts", "account", Scope.Global, Rights.Read | Rights.Append | Rights.AppendTo, roles);
    }

    private async Task<Dictionary<string, string?>> SiteSettingsAsync()
    {
        var key = Path.Combine(_folder, "site.pem");
        await File.WriteAllTextAsync(key, _portal.Key.CertificatePem(), Token);
        var role = _dataverse.AddRole("Portaqor application").Grant(Rights.All, [.. _dataverse.Tables.Keys]).GrantServiceUser();
        var (pages, jobs) = (_dataverse.Application("pages", role), _dataverse.Application("jobs", role));
        return new Dictionary<string, string?>
        {
            ["DOTNET_ENVIRONMENT"] = "Production",
            ["AZURE_POD_IDENTITY_AUTHORITY_HOST"] = _dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Identities:Pages"] = pages.ClientId.ToString("D"),
            ["Identities:Jobs"] = jobs.ClientId.ToString("D"),
            ["ConnectionStrings:Portaqor"] = await postgres.CreateDatabaseAsync(),
            ["Portaqor:Dataverse:Url"] = _dataverse.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Site:WebsiteId"] = _site.WebsiteId.ToString("D"),
            ["Portaqor:Site:Issuer"] = _portal.Issuer,
            ["Portaqor:Site:Origin"] = _portal.Url.GetLeftPart(UriPartial.Authority),
            ["Portaqor:Site:ClientId"] = _portal.ClientId,
            ["Portaqor:Site:PublicKeys:0"] = key,
            ["Portaqor:Proxy:None"] = "true",
            // For the example of a start check.
            ["Archive:Folder"] = _folder,
            ["Portaqor:Services:erp:Url"] = _service.Url.AbsoluteUri,
            ["Portaqor:Services:erp:AllowedNetworks"] = "127.0.0.0/8",
        };
    }

    private async Task<Dictionary<string, string?>> SettingsAsync()
    {
        var service = _service.Url.GetLeftPart(UriPartial.Authority);
        return new Dictionary<string, string?>(await SiteSettingsAsync())
        {
            ["DOC_STARTER"] = "on",
            ["Portaqor:Services:erp:TokenUrl"] = _service.TokenUrl.AbsoluteUri,
            ["Portaqor:Services:erp:ClientSecret"] = "invented-secret",
            ["Portaqor:Services:contracts:Url"] = service + "/",
            ["Portaqor:Services:contracts:AllowedNetworks"] = "127.0.0.0/8",
            ["Portaqor:Services:contracts:Key"] = "invented-key",
            ["Portaqor:Services:captcha:Url"] = service + "/",
            ["Portaqor:Services:captcha:AllowedNetworks"] = "127.0.0.0/8",
            ["Portaqor:Callers:shop:Secrets"] = "a secret of the shop, long enough",
            ["Portaqor:WebhookEndpoints:warehouse:Url"] = new Uri(_receiver.Url, "/hooks").AbsoluteUri,
            ["Portaqor:WebhookEndpoints:warehouse:AllowedNetworks"] = "127.0.0.0/8",
            ["Portaqor:WebhookEndpoints:warehouse:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
        };
    }

    [Fact]
    public async Task The_implicit_grant_guide_reads_only_the_callers_summary_directly_from_the_ERP()
    {
        _site.Assign(_ada, _site.Role("Order Desk"));
        var bram = _dataverse.Add("contact", new { firstname = "Bram", lastname = "Green" });
        var apiKey = Guid.NewGuid().ToString("N");
        var path = $"/orders/{_ada:D}/summary";
        _service.Client = null;
        _service.ApiKey = ("x-api-key", apiKey);
        _service.On("GET", path, _ => new JsonObject { ["openOrders"] = 5, ["internal"] = "private-erp-data" });

        var settings = await SiteSettingsAsync();
        settings["DOC_FRAGMENTS"] = "ImplicitGrant";
        settings["Portaqor:Services:erp:Key"] = apiKey;
        await DocExampleHost.RunAsync("Contracts", "settings-1", settings, "upgrade");
        await using var host = await DocExampleHost.StartAsync("Contracts", "settings-1", settings, [], ready: "/health/ready");
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Url };
        client.DefaultRequestHeaders.Add("Origin", settings["Portaqor:Site:Origin"]);
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");

        var valid = _portal.Token(_ada);
        var denied = _portal.Token(bram);
        await using var other = new FakePortal(issuer: _portal.Issuer);
        var forged = other.Token(_ada);
        _dataverse.Requests.Clear();
        await SummaryAsync(null, new { }, HttpStatusCode.Unauthorized);
        await SummaryAsync(forged, new { }, HttpStatusCode.Unauthorized);
        await SummaryAsync(denied, new { }, HttpStatusCode.Forbidden);
        await SummaryAsync(valid, new { contactId = bram }, HttpStatusCode.BadRequest);
        await SummaryAsync(valid, new { url = _receiver.Url }, HttpStatusCode.BadRequest);
        Assert.Empty(_receiver.Requests);
        Assert.Empty(_service.Requests);

        // Role checks can read contact and permission data. The orders live entirely in the ERP.
        await SummaryAsync(valid, new { }, HttpStatusCode.OK);
        Assert.Empty(_dataverse.Requests.Writes);
        Assert.NotEmpty(_dataverse.Requests.For("contact"));
        Assert.DoesNotContain(_dataverse.Requests.Operations, request => request.Table.StartsWith("smp_", StringComparison.Ordinal));
        _dataverse.Requests.Clear();
        await SummaryAsync(valid, new { }, HttpStatusCode.OK);
        Assert.Empty(_dataverse.Requests.All);

        Assert.Equal(2, _service.Requests.Count);
        // Even if the ERP echoes its own credential in an error, the page and host logs must not see it.
        _service.Script.Always(Reply.Status(500, $"private-erp-data: {apiKey}"));
        await SummaryAsync(valid, new { }, HttpStatusCode.InternalServerError);

        Assert.All(_service.Requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal(path, request.Address);
            Assert.Empty(request.Body);
            Assert.Equal(apiKey, request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.DoesNotContain(request.Headers.Values, value => value.Contains(valid, StringComparison.Ordinal));
        });
        var tokenParts = new[] { valid, denied, forged }.SelectMany(token => token.Split('.').Skip(1));
        foreach (var secret in tokenParts.Append(apiKey).Append("private-erp-data"))
            Assert.DoesNotContain(host.Output, line => line.Contains(secret, StringComparison.Ordinal));

        async Task SummaryAsync(string? token, object input, HttpStatusCode status)
        {
            client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.PostAsJsonAsync("/v1/customers/operations/orders.summary", input, Token);
            Assert.Equal(status, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(Token);
            var answer = response.Headers.ToString() + response.Content.Headers + text;
            Assert.DoesNotContain(apiKey, answer, StringComparison.Ordinal);
            Assert.DoesNotContain("private-erp-data", answer, StringComparison.Ordinal);
            if (status == HttpStatusCode.OK)
                Assert.True(JsonNode.DeepEquals(new JsonObject { ["openOrders"] = 5 }, JsonNode.Parse(text)));
        }
    }

    [Fact]
    public async Task The_preview_endpoint_uses_its_own_policy_and_grants_no_access_to_registered_operations()
    {
        var settings = await SettingsAsync();
        var reviewer = Guid.NewGuid(); // Known to the application only.
        settings["PreviewContact"] = reviewer.ToString("D");
        const string Names = "settings-1,settings-3,settings-4";
        await DocExampleHost.RunAsync("Contracts", Names, settings, "upgrade");
        await using var host = await DocExampleHost.StartAsync("Contracts", Names, settings, [], ready: "/health/ready");
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Url };
        client.DefaultRequestHeaders.Add("Origin", settings["Portaqor:Site:Origin"]);
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        var valid = _portal.Token(reviewer);
        var denied = _portal.Token(_ada);
        await using var other = new FakePortal(issuer: _portal.Issuer);
        var refused = other.Token(reviewer);
        var wrongIssuer = _portal.Create(new PortalContact(reviewer)).With(t => t.Claims["iss"] = "other.example.test").Sign();
        var wrongAudience = _portal.Create(new PortalContact(reviewer)).With(t => (t.Claims["aud"], t.Claims["appid"]) = ("other-client", "other-client")).Sign();

        // After readiness the PostgreSQL listener invalidates the startup permission snapshot.
        // Wait for the second site read before measuring requests made by the preview endpoint.
        await Eventually.TrueAsync(() => _dataverse.Requests.All.Count(request =>
            request.Finished.IsCompleted && request.Parts.Any(part => part.Table == "adx_website")) >= 2,
            TimeSpan.FromSeconds(30), "the first site permission refresh");
        _dataverse.Requests.Clear();
        await PreviewAsync(null, HttpStatusCode.Unauthorized);
        await PreviewAsync(refused, HttpStatusCode.Unauthorized);
        await PreviewAsync(wrongIssuer, HttpStatusCode.Unauthorized);
        await PreviewAsync(wrongAudience, HttpStatusCode.Unauthorized);
        await PreviewAsync(valid, HttpStatusCode.Unauthorized, origin: "https://other.example.test");
        await PreviewAsync(valid, HttpStatusCode.Unauthorized, address: "/preview?site=other");
        await PreviewAsync(denied, HttpStatusCode.Forbidden);
        await PreviewAsync(valid, HttpStatusCode.NoContent);
        Assert.Empty(_dataverse.Requests.All);
        await PostAsync(client, "operations/case.list", new { title = "Pump" }, expected: HttpStatusCode.Forbidden);

        foreach (var token in new[] { valid, denied, refused, wrongIssuer, wrongAudience })
            foreach (var part in token.Split('.').Skip(1))
                Assert.DoesNotContain(host.Output, line => line.Contains(part, StringComparison.Ordinal));

        async Task PreviewAsync(string? token, HttpStatusCode status, string? origin = null, string address = "/preview")
        {
            client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (origin is not null) request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Token));
        }
    }

    [Fact]
    public async Task The_file_bulk_job_schedule_and_catch_up_examples_run()
    {
        var settings = await SettingsAsync();
        const string Names = "settings-1,settings-3,settings-4";
        await DocExampleHost.RunAsync("Contracts", Names, settings, "upgrade");
        await using var host = await DocExampleHost.StartAsync("Contracts", Names, settings, [], ready: "/health/ready");
        using var ada = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Url };
        ada.DefaultRequestHeaders.Add("Origin", settings["Portaqor:Site:Origin"]);
        ada.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        ada.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _portal.Token(_ada));

        // Lists, with the FetchXML of the document and the access path of its settings.
        var list = await PostAsync(ada, "operations/case.list", new { title = "Pump" });
        Assert.Equal("Fernhollow North", (string?)list["items"]!.AsArray().Single()!["customer"]);

        // The compiled review example follows a trusted lookup to a parent outside Ada's permissions.
        var parent = _dataverse.Add("smp_case", new { smp_title = "Internal", smp_urgent = false });
        var child = _dataverse.Add("smp_case", new { smp_title = "Review requested", smp_contactid = _ada, smp_parentcaseid = parent, smp_urgent = false });
        var hidden = await PostAsync(ada, "operations/case.list", new { title = "Internal" });
        Assert.Empty(hidden["items"]!.AsArray());
        await PostAsync(ada, "operations/case.review", new { id = child }, "review-example-0001");
        Assert.Equal(true, _dataverse.Find("smp_case", parent)!["smp_urgent"]);
        Assert.Equal(false, _dataverse.Find("smp_case", child)!["smp_urgent"]);

        // Files.
        var content = "Invented report"u8.ToArray();
        var uploaded = await UploadAsync(ada, "operations/case.files.upload", new { recordId = _case }, "report.txt", content, "files-example-0001");
        var files = await PostAsync(ada, "operations/case.files.list", new { recordId = _case });
        Assert.Equal("report.txt", (string?)files["items"]!.AsArray().Single()!["name"]);
        using (var download = await ada.PostAsJsonAsync("/v1/customers/operations/case.files.download", new { recordId = _case, fileId = (Guid)uploaded["id"]! }, Token))
            Assert.Equal(content, await download.Content.ReadAsByteArrayAsync(Token));

        // Bulk: the job that imports the rows of a file.
        var import = await UploadAsync(ada, "jobs/case.import", new { }, "names.csv", "Pump\nValve\nWindow\n"u8.ToArray(), "import-example-0001", HttpStatusCode.Accepted);
        var imported = await FinishedAsync(ada, (Guid)import["id"]!);
        Assert.Equal(("succeeded", 3), ((string?)imported["state"], (int)imported["result"]!["created"]!));
        Assert.Equal(["Pump", "Valve", "Window"], _dataverse.Rows("smp_import").Select(row => (string)row["smp_name"]!).Order(StringComparer.Ordinal));

        // The handler of an operation that answers in its own words, on a column that is a date with a time, as in the sample environment.
        await PostAsync(ada, "operations/order.ship", new { orderId = _order, on = "2026-05-01T09:30:00Z" }, "ship-example-0001");
        Assert.Equal(new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Utc), (DateTime)_dataverse.Find("smp_order", _order)!["smp_shippedon"]!);

        // A job that calls another system and sends a webhook. Only handlers can start it, so the test has an operation that does.
        var send = await PostAsync(ada, "operations/test.send", new { orderId = _order }, "send-example-0001");
        Assert.Equal("succeeded", (string?)(await FinishedAsync(ada, (Guid)send))["state"]);
        Assert.Contains(_service.Requests, request => request.Method == "POST" && request.Address.EndsWith("/orders", StringComparison.Ordinal));
        var delivery = (await _receiver.WaitForAsync(1, TimeSpan.FromSeconds(30)))[0];
        Assert.Contains("\"order.sent\"", delivery.Text, StringComparison.Ordinal);

        // A job that waits for an approval.
        var close = await PostAsync(ada, "jobs/case.close", new { caseId = _case, reason = "Solved" }, "close-example-0001", HttpStatusCode.Accepted);
        var closing = (Guid)close["id"]!;
        await Eventually.TrueAsync(async () => (string?)(await GetAsync(ada, $"jobs/{closing}"))["state"] == "waiting", TimeSpan.FromSeconds(30), "the job to wait");
        await PostAsync(ada, $"jobs/{closing}/input", new { name = "approval", value = new { accepted = true } }, "approval-example-0001", HttpStatusCode.Accepted);
        Assert.Equal("succeeded", (string?)(await FinishedAsync(ada, closing))["state"]);
        Assert.Equal("Solved", (string?)_dataverse.Find("smp_case", _case)!["smp_closereason"]);

        // The schedule deletes old drafts, and the catch-up tells pages about the orders. Both are made due now; an instance sees that when it
        // reads its schedules again, at most half a minute later.
        await using var stream = await PageStream.OpenAsync(ada, "customers", new { scopes = new[] { new { name = "order", key = _order.ToString("D") } } });
        await stream.UntilAsync("ready");
        var database = settings["ConnectionStrings:Portaqor"]!;
        await DueAsync(database, "catchup:order-changes");
        await DueAsync(database, "nightly-cleanup");
        await stream.UntilAsync("changed", TimeSpan.FromSeconds(45));
        await Eventually.TrueAsync(() => _dataverse.Find("smp_draft", _draft) is null, TimeSpan.FromSeconds(45), "the old draft to be deleted");
    }

    /// <summary>The provider of the incoming-call example signs each retry of a delivery with a new time. The handler must still run once.</summary>
    [Fact]
    public async Task The_documented_provider_example_takes_a_delivery_that_is_signed_again_for_the_same_event()
    {
        var settings = await SettingsAsync();
        const string Names = "settings-1,settings-3,settings-4";
        await DocExampleHost.RunAsync("Contracts", Names, settings, "upgrade");
        await using var host = await DocExampleHost.StartAsync("Contracts", Names, settings, [], ready: "/health/ready");
        using var shop = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Url };
        var body = JsonSerializer.Serialize(new { orderId = _order, paymentId = "PAY-1", paidOn = "2026-05-01" });

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var first = await DeliverAsync(now - 2);
        var retried = await DeliverAsync(now);

        Assert.Equal((string?)first["reference"], (string?)retried["reference"]);
        // The start warns about a header that names no event.
        Assert.DoesNotContain(host.Output, line => line.Contains("counts as event ID only", StringComparison.Ordinal));

        async Task<JsonNode> DeliverAsync(long time)
        {
            var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings["Portaqor:Callers:shop:Secrets"]!), Encoding.UTF8.GetBytes($"{time}.{body}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/hooks/shop/order.paid") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("x-shop-time", time.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("x-shop-signature", Convert.ToHexStringLower(signature));
            request.Headers.Add("x-shop-delivery", "DELIVERY-1");
            return await AnswerAsync(shop, request, "shop", HttpStatusCode.Accepted);
        }
    }

    private static async Task<JsonNode> PostAsync(HttpClient client, string address, object input, string? key = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/{address}") { Content = JsonContent.Create(input) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await AnswerAsync(client, request, address, expected);
    }

    private static async Task<JsonNode> UploadAsync(
        HttpClient client, string address, object input, string name, byte[] content, string key, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(JsonSerializer.Serialize(input, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"), "input" },
            { new ByteArrayContent(content), "file", name },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/{address}") { Content = form };
        request.Headers.Add("Idempotency-Key", key);
        return await AnswerAsync(client, request, address, expected);
    }

    private static async Task<JsonNode> AnswerAsync(HttpClient client, HttpRequestMessage request, string address, HttpStatusCode expected)
    {
        using var response = await client.SendAsync(request, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.StatusCode == expected, $"{address}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> GetAsync(HttpClient client, string address)
    {
        using var response = await client.GetAsync($"/v1/customers/{address}", Token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Token))!;
    }

    private static async Task<JsonNode> FinishedAsync(HttpClient client, Guid job)
    {
        JsonNode state = null!;
        await Eventually.TrueAsync(async () => (string?)(state = await GetAsync(client, $"jobs/{job}"))["state"] is not ("queued" or "running" or "waiting"),
            TimeSpan.FromSeconds(30), $"job {job}");
        return state;
    }

    private static async Task DueAsync(string database, string schedule)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand($"UPDATE portaqor.schedule SET next_due_at = now() - interval '1 second' WHERE name = '{schedule}'", connection);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
    }

}
