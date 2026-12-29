using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Vestige;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>Rows that leave the page: as a file for an administrator, and as JSON for another support tool.</summary>
public sealed class StaffExportTests(PostgresFixture postgres)
{
    private const string Audience = "77777777-2222-4333-8444-555555555555";

    private static readonly string[] Roles = ["Reader"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_export_limit_and_the_lists_an_API_may_read_are_independent()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Portaqor:Admin:DataAudience"] = Audience,
            ["Portaqor:Admin:DataLists"] = "jobs",
            ["Portaqor:Admin:DataPageSize"] = "2",
            ["Portaqor:Admin:DisabledActions:0"] = "problem.export",
            ["Portaqor:Admin:ExportRows"] = "1",
        });
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        Assert.DoesNotContain("/api/problems/export", (await browser.OpenAsync("/admin/problems")).Text, StringComparison.Ordinal);
        Assert.Contains("at most the newest 1?", (await browser.OpenAsync("/admin/audit")).Text, StringComparison.Ordinal);
        var (status, answer) = await ExportAsync(browser, "/admin/api/audit/export?format=json");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, JsonElement.Parse(answer.GetProperty("file").GetProperty("content").GetString()!).GetArrayLength());
        Assert.Contains("Older rows match", answer.GetProperty("message").GetString(), StringComparison.Ordinal);
        foreach (var format in new[] { "csv", "json" })
            Assert.Equal(HttpStatusCode.Forbidden, (await ExportAsync(browser, "/admin/api/problems/export?format=" + format)).Status);

        var token = site.Provider.AccessToken(StaffSite.Vik, Audience);
        var (_, jobs) = await GetAsync(site, "/admin/data/jobs", token);
        Assert.Equal(2, jobs.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(site, "/admin/data/jobs?limit=3", token)).Status);
        foreach (var path in new[] { $"jobs/{StoredWorld.Failed}", "audit", "problems", "webhooks", "incoming", "overview" })
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(site, "/admin/data/" + path, token)).Status);
    }

    [Fact]
    public async Task Restricted_viewers_cannot_open_another_page_or_use_a_cached_role_for_its_data()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Portaqor:Admin:DataAudience"] = Audience,
            ["Portaqor:Admin:ViewerPages:0"] = "overview",
            ["Portaqor:Admin:ViewerPages:1"] = "jobs",
        });
        await StoredWorld.AddAsync(site.Source);
        var viewer = await site.SignInAsync(StaffSite.Vik);
        var token = site.Provider.AccessToken(StaffSite.Vik, Audience);
        var page = await viewer.OpenAsync("/admin/jobs");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("href=\"/admin/audit\"", page.Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(site, "/admin/data/jobs", token)).Status);
        foreach (var path in new[] { "audit", "problems", "webhooks", "incoming", $"jobs/{StoredWorld.Failed}" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.OpenAsync("/admin/" + path)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(site, "/admin/data/" + path, token)).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.OpenAsync("/admin/reference")).Status);
        var admin = await site.SignInAsync(StaffSite.Ana);
        Assert.Equal(HttpStatusCode.OK, (await admin.OpenAsync("/admin/audit")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(site, "/admin/data/audit", site.Provider.AccessToken(StaffSite.Ana, Audience))).Status);
    }

    [Fact]
    public async Task Only_administrators_can_read_data_when_required_and_roles_can_be_checked_on_every_read()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Portaqor:Admin:DataAudience"] = Audience, ["Portaqor:Admin:DataAdminsOnly"] = "true", ["Portaqor:Admin:RoleCache"] = "00:00:00",
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(site, "/admin/data/jobs", site.Provider.AccessToken(StaffSite.Vik, Audience))).Status);
        var token = site.Provider.AccessToken(StaffSite.Ana, Audience);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(site, "/admin/data/jobs", token)).Status);
        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(site, "/admin/data/jobs", token)).Status);
    }

    [Fact]
    public async Task An_export_holds_the_rows_of_the_filter_and_is_audited_itself()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, originator_name, code, status, reason, duration_ms, reference)
            VALUES ($1, now(), 'main', 'customers', 'operation case.archive', 'system', ' =HYPERLINK("https://x.example.test")', 'failed', 500, 'one, "two"' || chr(10) || 'three ' || chr(8238), 5, 'F0RM-0001'),
                   ($2, now(), 'main', 'customers', 'operation case.archive', 'system', 'erp', 'failed', 500, '＋1', 5, 'F0RM-0002')
            """, StoredWorld.Id(60), StoredWorld.Id(61));
        var browser = await site.SignInAsync(StaffSite.Ana);

        var (status, answer) = await ExportAsync(browser, "/admin/api/problems/export?format=csv&code=failed");
        Assert.True(status == HttpStatusCode.OK, $"{answer}");
        var file = answer.GetProperty("file");
        Assert.Matches(@"^portaqor-problems-\d{8}-\d{6}\.csv$", file.GetProperty("name").GetString());
        Assert.Equal("Exported 2 rows.", answer.GetProperty("message").GetString());
        var text = file.GetProperty("content").GetString()!;
        Assert.StartsWith("\uFEFFid,at,environment,site,operation,code,status,reason,", text, StringComparison.Ordinal);
        Assert.Contains("F0RM-0001", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DEN1-ED01", text, StringComparison.Ordinal);
        // A spreadsheet must not run what somebody else wrote, also not after a space or in wide letters.
        Assert.Contains("\"' =HYPERLINK(\"\"https://x.example.test\"\")\"", text, StringComparison.Ordinal);
        Assert.Contains("\"'＋1\"", text, StringComparison.Ordinal);
        Assert.Contains("\"one, \"\"two\"\"\nthree \uFFFD\"", text, StringComparison.Ordinal);
        Assert.Equal(("succeeded", StaffSite.Ana.ObjectId.ToString("D")), ((await site.Source.AuditAsync("problem.export")).Outcome, (await site.Source.AuditAsync("problem.export")).Person));

        // The same columns as JSON, and what the page hides is in neither.
        (status, answer) = await ExportAsync(browser, $"/admin/api/audit/export?format=json&contact={StoredWorld.Contact:D}&reference=AVD1-T001");
        Assert.Equal(HttpStatusCode.OK, status);
        var rows = JsonElement.Parse(answer.GetProperty("file").GetProperty("content").GetString()!);
        Assert.Equal((1, "smp_case", StoredWorld.Case), (rows.GetArrayLength(), rows[0].GetProperty("recordTable").GetString(), rows[0].GetProperty("recordId").GetGuid()));
        // Whose rows somebody took is said in the column that an erasure clears, and not in the text.
        var (contact, notes) = (await site.Source.ScalarAsync<Guid>("SELECT record_id FROM portaqor.audit_entry WHERE operation = 'staff audit.export' AND record_table = 'contact'"),
            await site.Source.ScalarAsync<string>("SELECT detail::text FROM portaqor.audit_entry WHERE operation = 'staff audit.export'"));
        Assert.Equal(StoredWorld.Contact, contact);
        Assert.Contains("audit as JSON", notes, StringComparison.Ordinal);
        Assert.Contains("reference=AVD1-T001", notes, StringComparison.Ordinal);
        Assert.DoesNotContain(StoredWorld.Contact.ToString("D"), notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Erasing_a_contact_finds_the_exports_that_asked_for_it()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        // A record can be a contact, and an ID can be written without hyphens.
        foreach (var filter in new[] { $"contact={StoredWorld.Contact:N}", $"record={StoredWorld.Contact:D}", $"record={StoredWorld.Case:B}" })
            Assert.Equal(HttpStatusCode.OK, (await ExportAsync(browser, $"/admin/api/audit/export?format=json&{filter}")).Status);
        Assert.Equal("audit as JSON, filters: contact=one contact|audit as JSON, filters: record=one record|audit as JSON, filters: record=one record", await site.Source.ScalarAsync<string>(
            "SELECT string_agg(detail->'notes'->>0, '|' ORDER BY id) FROM portaqor.audit_entry WHERE operation = 'staff audit.export'"));

        // Also when the list covered several environments, of which another one is erased.
        var data = site.Product.Services.GetRequiredService<ContactData>();
        await data.EraseAsync(AuditEntry.ForCommand("other", null, "contact.erase"), StoredWorld.Contact, _ => { }, Token);

        Assert.Equal(StoredWorld.Case, await site.Source.ScalarAsync<Guid>("SELECT record_id FROM portaqor.audit_entry WHERE operation = 'staff audit.export' AND erased_at IS NULL"));
        Assert.Equal(2, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation = 'staff audit.export' AND erased_at IS NOT NULL AND record_id IS NULL AND detail IS NULL"));
    }

    [Fact]
    public async Task An_export_says_when_there_is_more_and_refuses_a_wrong_filter()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, originator_name, code, status, duration_ms, reference)
            SELECT gen_random_uuid(), now(), 'main', 'customers', 'operation case.update', 'system', 'erp', 'failed', 500, 1, 'MANY-0001' FROM generate_series(1, 10001)
            """);
        var browser = await site.SignInAsync(StaffSite.Ana);

        var (status, answer) = await ExportAsync(browser, "/admin/api/problems/export?format=json");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(10_000, JsonElement.Parse(answer.GetProperty("file").GetProperty("content").GetString()!).GetArrayLength());
        Assert.StartsWith("Exported the newest 10,000 rows. Older rows match too", answer.GetProperty("message").GetString(), StringComparison.Ordinal);

        foreach (var query in new[] { "?format=json&contact=half", "?format=xml", "" })
        {
            (status, answer) = await ExportAsync(browser, "/admin/api/problems/export" + query);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.False(answer.TryGetProperty("file", out var file) && file.ValueKind is JsonValueKind.Object);
        }

        // Only administrators have the buttons, and they carry the filters of the page.
        Assert.Contains("data-post=\"/admin/api/problems/export?code=failed&amp;format=csv\"", (await browser.OpenAsync("/admin/problems?code=failed")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/export", (await browser.OpenAsync("/admin/problems?contact=half")).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/export", (await (await site.SignInAsync(StaffSite.Vik)).OpenAsync("/admin/problems")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_tool_reads_what_the_pages_show()
    {
        await using var site = await StartWithDataAsync();
        await StoredWorld.AddAsync(site.Source);
        var token = site.Provider.AccessToken(StaffSite.Vik, Audience);

        foreach (var (list, count) in new[] { ("jobs", 8), ("problems", 1), ("webhooks", 1), ("incoming", 1) })
        {
            var (status, answer) = await GetAsync(site, $"/admin/data/{list}", token);
            Assert.True(status == HttpStatusCode.OK, $"{list}: {status} {answer}");
            Assert.True(answer.GetProperty("items").GetArrayLength() == count, $"{list}: {answer}");
            Assert.DoesNotContain(StoredWorld.Payload, answer.GetRawText(), StringComparison.Ordinal);
        }

        var (_, failed) = await GetAsync(site, "/admin/data/jobs?state=failed&limit=1", token);
        Assert.Equal(StoredWorld.Sending, failed.GetProperty("items")[0].GetProperty("id").GetGuid());
        var (_, next) = await GetAsync(site, $"/admin/data/jobs?state=failed&limit=1&before={failed.GetProperty("next").GetString()}", token);
        Assert.Equal(StoredWorld.Failed, next.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("next").ValueKind);

        var (found, job) = await GetAsync(site, $"/admin/data/jobs/{StoredWorld.Failed}", token);
        Assert.Equal((HttpStatusCode.OK, "failed", 3, "load"), (found, job.GetProperty("state").GetString(), job.GetProperty("timeline").GetArrayLength(), job.GetProperty("steps")[0].GetProperty("name").GetString()));
        Assert.DoesNotContain(StoredWorld.Payload, job.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(3, job.GetProperty("totals").GetProperty("timeline").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(site, $"/admin/data/jobs/{StoredWorld.Id(99)}", token)).Status);

        var (_, overview) = await GetAsync(site, "/admin/data/overview?environment=main&site=customers", token);
        Assert.Equal((1, 1), (overview.GetProperty("running").GetInt32(), overview.GetProperty("queued").GetInt32()));
        Assert.True(overview.GetProperty("signals").GetArrayLength() > 0);

        // A filter that nobody knows would show more than was asked for.
        foreach (var wrong in new[] { "jobs?stat=failed", "jobs?contact=half", "jobs?limit=0", "jobs?limit=501", "jobs?before=x", "overview?site=missing", "overview?stie=customers", "overview?environment=missing&site=customers" })
            Assert.True((await GetAsync(site, "/admin/data/" + wrong, token)).Status == HttpStatusCode.BadRequest, wrong);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(site, "/admin/data/sessions", token)).Status);
        using var post = new HttpRequestMessage(HttpMethod.Post, "/admin/data/jobs") { Content = JsonContent.Create(new { }) };
        post.Headers.Authorization = new("Bearer", token);
        using var http = new HttpClient { BaseAddress = site.Product.Url };
        using var refused = await http.SendAsync(post, Token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, refused.StatusCode);
    }

    [Fact]
    public async Task Only_an_access_token_of_somebody_with_a_role_opens_the_data()
    {
        await using var site = await StartWithDataAsync();
        await StoredWorld.AddAsync(site.Source);
        var provider = site.Provider;
        foreach (var (name, token) in new (string, string?)[]
        {
            ("none", null), ("no token", "x"), ("another audience", provider.AccessToken(StaffSite.Ana, FakeIdentityProvider.ClientId)),
            ("expired", provider.AccessToken(StaffSite.Ana, Audience, claims => claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds())),
            ("another tenant", provider.AccessToken(StaffSite.Ana, Audience, claims => claims["tid"] = Guid.NewGuid().ToString("D"))),
            ("another issuer", provider.AccessToken(StaffSite.Ana, Audience, claims => claims["iss"] = "https://login.example.test/v2.0")),
            ("nobody", provider.AccessToken(StaffSite.Ana, Audience, claims => claims.Remove("oid"))),
            // As a sign-in on a page gives it, with roles of an application but without the program that asked.
            ("an ID token", provider.AccessToken(StaffSite.Ana, Audience, claims => { claims.Remove("azp"); claims.Remove("scp"); claims["roles"] = Roles; })),
        })
        {
            var (status, answer) = await GetAsync(site, "/admin/data/jobs", token);
            Assert.True(status == HttpStatusCode.Unauthorized && !answer.TryGetProperty("items", out _), $"{name}: {status} {answer}");
        }

        using (provider.WrongKey = System.Security.Cryptography.RSA.Create(2048)) Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(site, "/admin/data/jobs", provider.AccessToken(StaffSite.Ana, Audience))).Status);
        provider.WrongKey = null;
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(site, "/admin/data/jobs", provider.AccessToken(StaffSite.Nora, Audience))).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(site, "/admin/data/jobs", provider.AccessToken(StaffSite.Ana, Audience))).Status);

        // The session of the page counts for the page only, so no script of another site can use it here.
        var browser = await site.SignInAsync(StaffSite.Ana);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.OpenAsync("/admin/data/jobs")).Status);
    }

    [Fact]
    public async Task Without_the_setting_there_is_no_data()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        Assert.DoesNotContain(StaffPageTests.Endpoints(site.Product.Services), endpoint => endpoint.RoutePattern.RawText!.Contains("/data", StringComparison.Ordinal));
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = site.Product.Url };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/data/jobs");
        request.Headers.Authorization = new("Bearer", site.Provider.AccessToken(StaffSite.Ana, Audience));
        using var response = await http.SendAsync(request, Token);
        // The sign-in of the page, as for every unknown address.
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private Task<StaffSite> StartWithDataAsync() => StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:DataAudience"] = Audience });

    private static async Task<(HttpStatusCode Status, JsonElement Answer)> GetAsync(StaffSite site, string address, string? token)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = site.Product.Url };
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        using var response = await http.SendAsync(request, Token);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Answer)> ExportAsync(StaffBrowser browser, string address)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(StaffSite.PublicUrl, address)) { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Origin", StaffSite.PublicUrl.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("X-Portaqor-Staff", "1");
        using var response = await browser.SendAsync(request);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }
}
