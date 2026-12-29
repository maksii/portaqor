using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed partial class StaffPageTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_page_contains_stored_content_or_markup_of_others()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var markup = 0;

        foreach (var address in Addresses(site))
        {
            using var response = await browser.GetAsync(address);
            var text = await response.Content.ReadAsStringAsync(Token);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address}: {response.StatusCode}\n{site.Product.Logs}");
            Assert.DoesNotContain(StoredWorld.Payload, text, StringComparison.Ordinal);
            Assert.DoesNotContain("<img", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(InlineCode(), text);
            markup += Regex.Count(text, Regex.Escape("&lt;img src=x onerror=alert(1)&gt;"));

            Assert.Equal("require-corp", response.Headers.GetValues("Cross-Origin-Embedder-Policy").Single());
            var policy = response.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'", policy, StringComparison.Ordinal);
            Assert.Contains("frame-ancestors 'none'; require-trusted-types-for 'script'", policy, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            Assert.Equal("noindex, nofollow", response.Headers.GetValues("X-Robots-Tag").Single());
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        }

        // Else this test would pass with empty pages.
        Assert.True(markup >= 8, $"The markup was shown as text {markup} times.");
    }

    [Theory]
    [InlineData("/admin", "worker-1", "1.0.0", "5,312", "Unavailable", "1,234", ">API<", ">Worker<")]
    [InlineData("/admin/jobs", "old.type", "FA1K-ED01", "erp", "65%")]
    [InlineData("/admin/jobs/01900000-0000-7000-8000-000000000001", "Row 12 is broken", "load", "approval", "The import stopped at row 12", "https://telemetry.example.test/trace/0af7651916cd43dd8448eb211c80319c?ref=FA1K-ED01")]
    [InlineData("/admin/schedules", "nightly", "0 2 * * *", "Europe/Berlin")]
    [InlineData("/admin/incoming", "evt-1", "H00K-0001", "order")]
    [InlineData("/admin/webhooks", "Paused", "order.changed", "503", "Service unavailable")]
    [InlineData("/admin/problems", "No permission reaches this record", "DEN1-ED01", "case.update")]
    [InlineData("/admin/reference?number=denl-edoi", "No permission reaches this record", "Denied: the case belongs to another account", "Portaqor.Threshold")]
    [InlineData("/admin/audit", "Priority raised", ">Unknown<", "Customer")]
    [InlineData("/admin/logging", "case.update", "Command line")]
    [InlineData("/admin/temporary", "text/csv", "1.8 MB")]
    // PostgreSQL takes no U+0000, also not as a filter. It matches nothing.
    [InlineData("/admin/jobs?type=%00", "No jobs match.")]
    [InlineData("/admin/reference?number=a%00", "Nothing is stored under this reference.")]
    public async Task A_page_shows_what_is_stored(string address, params string[] expected)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var (status, _, text) = await browser.OpenAsync(address);

        Assert.Equal(HttpStatusCode.OK, status);
        text = WebUtility.HtmlDecode(text);
        Assert.All(expected, part => Assert.Contains(part, text, StringComparison.Ordinal));
        // A viewer is not offered what would be refused. Signing out is for everybody.
        Assert.Equal(["/admin/api/sign-out"], Post().Matches(text).Select(match => match.Groups[1].Value));
    }

    [Fact]
    public async Task Paused_pages_explain_how_to_release_a_group_and_restart_schedules()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Paused"] = "true" });
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        foreach (var address in new[] { "/admin", $"/admin/jobs/{StoredWorld.Queued}" })
        {
            var text = (await browser.OpenAsync(address)).Text;
            Assert.Contains("work list", text, StringComparison.Ordinal);
            Assert.Contains("work release --site NAME --type TYPE", text, StringComparison.Ordinal);
            Assert.Contains("Portaqor:Paused", text, StringComparison.Ordinal);
        }

        await site.Source.ExecuteAsync("UPDATE portaqor.job SET released = true WHERE id = $1", StoredWorld.Queued);
        var released = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Queued}")).Text;
        Assert.DoesNotContain("work release", released, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_installation_shows_every_page_without_data()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        foreach (var address in Addresses(site).Where(address => !address.Contains("/jobs/", StringComparison.Ordinal)))
            Assert.True((await browser.OpenAsync(address)).Status == HttpStatusCode.OK, address);

        Assert.Equal(HttpStatusCode.NotFound, (await browser.OpenAsync($"/admin/jobs/{Guid.NewGuid()}")).Status);
        var (status, _, text) = await browser.OpenAsync("/admin/nothing/here");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("Ana Admin", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_session_every_page_asks_for_the_sign_in()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = site.Browser();
        using var signedOut = await browser.GetAsync("/admin/signed-out");
        Assert.Equal("noindex, nofollow", signedOut.Headers.GetValues("X-Robots-Tag").Single());
        foreach (var session in new[] { null, "", "x", new string('A', 43), Convert.ToBase64String(new byte[64]) })
        {
            if (session is not null) browser.Session = session;
            foreach (var address in Addresses(site).Append("/admin/nothing"))
            {
                using var response = await browser.GetAsync(address);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.StartsWith("https://staff.example.test/admin/sign-in?return=%2Fadmin", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
                Assert.Empty(await response.Content.ReadAsStringAsync(Token));
            }
        }
    }

    [Fact]
    public async Task A_long_list_is_read_page_by_page_and_every_filter_counts()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, state, finished_at, reference)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'main', 'customers', CASE n % 3 WHEN 0 THEN 'import' ELSE 'export' END, 1, 'contact',
                   CASE n % 2 WHEN 0 THEN $1 ELSE gen_random_uuid() END, CASE n % 5 WHEN 0 THEN 'failed' ELSE 'succeeded' END, now(), 'AAAA-' || lpad(n::text, 4, '0')
              FROM generate_series(1, 120) n
            """,
            StoredWorld.Contact);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var seen = new List<string>();
        var sizes = new List<int>();
        for (var next = "/admin/jobs"; next is not null;)
        {
            var text = (await browser.OpenAsync(next)).Text;
            var rows = JobLink().Matches(text).Select(match => match.Groups[1].Value).ToList();
            seen.AddRange(rows);
            sizes.Add(rows.Count);
            next = Older().Match(text) is { Success: true } older ? WebUtility.HtmlDecode(older.Groups[1].Value) : null;
        }

        Assert.Equal([50, 50, 20], sizes);
        Assert.Equal(Enumerable.Range(1, 120).Reverse().Select(number => StoredWorld.Id(number).ToString("D")), seen);

        await CountsAsync("?state=failed", 24);
        await CountsAsync("?type=import", 40);
        await CountsAsync($"?contact={StoredWorld.Contact}&state=failed&type=import", 4);
        await CountsAsync("?reference=aaaa+0042", 1);
        await CountsAsync($"?job={StoredWorld.Id(42)}", 1);
        await CountsAsync($"?job={StoredWorld.Id(42)}&state=failed", 0);
        await CountsAsync("?job=bad", 0);
        // A link may have been saved before the service moved. Never silently widen a stale filter.
        await CountsAsync("?state=failed&environment=main", 24);
        await CountsAsync("?state=failed&environment=main&site=customers", 24);
        await CountsAsync("?state=failed&environment=other", 0);
        await CountsAsync("?state=failed&site=other", 0);
        await CountsAsync("?state=unknown", 0);
        // A mistyped filter must not show the rows of everybody.
        await CountsAsync("?contact=0c000000", 0);
        await CountsAsync("?type=%27%20OR%201%3D1%20--", 0);

        async Task CountsAsync(string query, int count)
        {
            var text = (await browser.OpenAsync($"/admin/jobs{query}")).Text;
            Assert.True(JobLink().Count(text) == count, $"{query}: {JobLink().Count(text)} in place of {count}");
        }
    }

    [Fact]
    public async Task A_job_has_its_own_audit_across_references_and_shows_a_lost_lease()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET lease_until = now() - interval '1 minute' WHERE id = $1", StoredWorld.Running);
        await site.Source.ExecuteAsync("UPDATE portaqor.audit_entry SET job_id = $1 WHERE job_id IS NULL", StoredWorld.Failed);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var audit = (await browser.OpenAsync($"/admin/audit?job={StoredWorld.Failed}")).Text;
        Assert.Contains("AVD1-T001", audit, StringComparison.Ordinal);
        Assert.Contains("FA1K-ED01", audit, StringComparison.Ordinal);
        var unknown = (await browser.OpenAsync($"/admin/audit?job={StoredWorld.Failed}&unknown=1")).Text;
        Assert.Contains("FA1K-ED01", unknown, StringComparison.Ordinal);
        Assert.DoesNotContain("AVD1-T001", unknown, StringComparison.Ordinal);
        Assert.Contains("No entries match.", (await browser.OpenAsync($"/admin/audit?job={StoredWorld.Running}")).Text, StringComparison.Ordinal);
        var invalid = (await browser.OpenAsync("/admin/audit?job=bad")).Text;
        Assert.Contains("Enter the whole ID", invalid, StringComparison.Ordinal);
        Assert.DoesNotContain("No entries match.", invalid, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", invalid, StringComparison.Ordinal);

        var job = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Running}")).Text;
        Assert.Contains("worker-1", job, StringComparison.Ordinal);
        Assert.Contains("lease has expired", job, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin/audit?job={StoredWorld.Running}\"", job, StringComparison.Ordinal);
        Assert.DoesNotContain("Cancel job", job, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_job_previews_the_final_reason_and_keeps_the_full_text_in_its_timeline()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var address = $"/admin/jobs/{StoredWorld.Failed}";
        var longReason = new string('X', 199) + "📦 " + StoredWorld.Markup + " end";
        await site.Source.ExecuteAsync(
            "UPDATE portaqor.job_timeline SET detail = jsonb_build_object('message', $1::text) WHERE job_id = $2 AND kind = 'failed'",
            longReason, StoredWorld.Failed);
        var page = (await browser.OpenAsync(address)).Text;
        var parts = page.Split("Retry failed job", 2, StringSplitOptions.None);
        Assert.Equal(2, parts.Length);
        Assert.Contains(new string('X', 199) + "…", WebUtility.HtmlDecode(parts[0]), StringComparison.Ordinal);
        Assert.Contains("href=\"#timeline\"", parts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("<img", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(longReason, WebUtility.HtmlDecode(parts[1]), StringComparison.Ordinal);

        await site.Source.ExecuteAsync("DELETE FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'failed'", StoredWorld.Failed);
        page = (await browser.OpenAsync(address)).Text;
        Assert.Contains("No failure reason was recorded.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("unavailable", page.Split("Retry failed job", 2, StringSplitOptions.None)[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reason_of_an_error_stays_in_the_log()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await site.Source.ExecuteAsync("ALTER TABLE portaqor.schedule RENAME TO schedule_secret");

        var (status, _, text) = await browser.OpenAsync("/admin/schedules");

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.DoesNotContain("schedule_secret", text, StringComparison.Ordinal);
        var reference = ReferenceText().Match(text).Value;
        Assert.Contains(site.Product.Logs.Entries, entry => entry.Contains(reference, StringComparison.Ordinal) && entry.Contains("42P01", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_script_of_another_origin_reads_nothing_although_the_host_allows_it()
    {
        await using var site = await StaffSite.StartAsync(postgres, services: services =>
        {
            services.AddCors(cors => cors.AddDefaultPolicy(policy => policy.SetIsOriginAllowed(_ => true).AllowCredentials().AllowAnyHeader().AllowAnyMethod()));
            services.AddSingleton<IStartupFilter>(new Cors());
        });
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);

        using var foreign = new HttpRequestMessage(HttpMethod.Get, "https://staff.example.test/admin/jobs");
        foreign.Headers.Add("Origin", "https://portal.example.test");
        using var refused = await browser.SendAsync(foreign);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.DoesNotContain("FA1K", await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        // The host did allow it.
        Assert.Equal("https://portal.example.test", refused.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Files_of_the_page_come_from_the_product_and_are_read_again_only_after_a_change()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = site.Browser();
        foreach (var name in new[] { "staff.css", "staff.js", "icon.svg" })
        {
            using var response = await browser.GetAsync($"/admin/assets/{name}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(Token);
            if (name == "icon.svg") Assert.Equal(await File.ReadAllTextAsync(Repository.PathOf("docs", "images", "mark.svg"), Token), text);
            // Nothing is loaded from elsewhere, so the page works offline.
            Assert.DoesNotMatch(@"https?://(?!www\.w3\.org/2000/svg)|@import|innerHTML|eval\(", text);

            using var again = new HttpRequestMessage(HttpMethod.Get, $"https://staff.example.test/admin/assets/{name}");
            again.Headers.IfNoneMatch.Add(response.Headers.ETag!);
            using var same = await browser.SendAsync(again);
            Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        }
    }

    [Fact]
    public async Task Without_the_package_there_is_no_staff_page_and_nothing_is_missing()
    {
        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Services = services => Assert.DoesNotContain(services, service => service.ServiceType.Assembly == typeof(StaffSessions).Assembly) });
        using var client = new HttpClient { BaseAddress = product.Url };
        foreach (var address in new[] { "/admin", "/admin/jobs", "/admin/sign-in", "/admin/assets/staff.js" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri(address, UriKind.Relative), Token)).StatusCode);
        Assert.Empty(Endpoints(product.Services));
    }

    internal static IEnumerable<RouteEndpoint> Endpoints(IServiceProvider services) => services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        .Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/admin", StringComparison.Ordinal));

    /// <summary>Every page of the staff page, so a new one is tested too.</summary>
    internal static IReadOnlyList<string> Addresses(StaffSite site)
    {
        var all = Endpoints(site.Product.Services).Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("GET"))
            .Select(endpoint => endpoint.RoutePattern.RawText!.TrimEnd('/'))
            .Where(path => !path.StartsWith("/admin/assets/", StringComparison.Ordinal) && !path.StartsWith("/admin/sign", StringComparison.Ordinal) && !path.Contains("**", StringComparison.Ordinal))
            .Select(path => path.Replace("{id:guid}", StoredWorld.Failed.ToString("D"), StringComparison.Ordinal)).ToList();
        Assert.True(all.Count >= 11 && all.All(path => !path.Contains('{')), string.Join(' ', all));
        return [.. all, "/admin/reference?number=FA1K-ED01", "/admin/reference?number=DEN1-ED01"];
    }

    private sealed class Cors : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseCors();
            next(app);
        };
    }

    [GeneratedRegex("""<script(?! src="/admin/assets/staff\.js" defer>)|<style|\sstyle=|\son[a-z]+\s*=\s*"|javascript:""", RegexOptions.IgnoreCase)]
    private static partial Regex InlineCode();

    [GeneratedRegex("data-post=\"([^\"]+)\"")]
    private static partial Regex Post();

    [GeneratedRegex("""href="/admin/jobs/([0-9a-f-]{36})""")]
    private static partial Regex JobLink();

    [GeneratedRegex("""rel="next" href="([^"]+)""")]
    private static partial Regex Older();

    [GeneratedRegex("[0-9A-Z]{4}-[0-9A-Z]{4}(?=<)")]
    private static partial Regex ReferenceText();
}
