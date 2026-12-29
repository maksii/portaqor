using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Admin;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Admin;

public sealed class DashboardTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Jobs_without_a_worker_are_checked_per_version_instead_of_once_per_job()
    {
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres));
        await test.ExecuteAsync("""
            INSERT INTO portaqor.instance (id, name, version, roles, job_types)
            SELECT gen_random_uuid(), 'worker', '1', ARRAY['Worker'], ARRAY['import:1'] FROM generate_series(1, 16);
            INSERT INTO portaqor.instance (id, name, version, roles, job_types, seen_at)
            VALUES (gen_random_uuid(), 'old', '2', ARRAY['Worker'], ARRAY['import:2'], now() - interval '1 hour');
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, reference, run_after)
            SELECT gen_random_uuid(), 'main', 'customers', 'import', 1 + n % 2, 'visitor', 'TEST-0001', now() FROM generate_series(1, 10000) n;
            ANALYZE portaqor.instance;
            ANALYZE portaqor.job
            """);

        var unsupported = Assert.Single((await new AdminQueries(test.Database).OverviewAsync(Token))[2]);
        Assert.Equal(2L, unsupported.Number("job_version"));
        Assert.Equal(5000L, unsupported.Number("jobs"));

        var plan = (string)(await test.ScalarAsync("EXPLAIN (ANALYZE, FORMAT JSON) " + EngineSql.NobodyKnows))!;
        var root = JsonElement.Parse(plan)[0].GetProperty("Plan");
        // Even a nested loop has only two versions to compare with sixteen workers.
        Assert.True(Comparisons(root) <= 32, plan);

        static long Comparisons(JsonElement node) =>
            (node.TryGetProperty("Rows Removed by Join Filter", out var removed) ? removed.GetInt64() : 0)
            + (node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().Sum(Comparisons) : 0);
    }

    [Theory]
    [InlineData(true, "ready.paused", 1, 60)]
    [InlineData(false, "ready.normal", 2, 600)]
    public async Task Queue_metrics_and_the_dashboard_agree_on_which_jobs_can_start(bool paused, string type, int ready, int oldestSeconds)
    {
        var database = await Schema.CreateDatabaseAsync(postgres);
        await using var source = NpgsqlDataSource.Create(database);
        await source.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, run_after, released)
            VALUES (gen_random_uuid(), 'main', 'customers', $1, 1, 'system', 'erp', 'W41T-0001', now() - interval '10 minutes', false),
                   (gen_random_uuid(), 'main', 'customers', $1, 1, 'system', 'erp', 'W41T-0002', now() - interval '1 minute', true),
                   (gen_random_uuid(), 'main', 'customers', $1, 1, 'system', 'erp', 'W41T-0003', now() + interval '1 hour', true)
            """, type);

        // Other hosts share this meter and can reset a missing job type to zero.
        var measured = new ConcurrentDictionary<string, double>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Portaqor" && instrument.Name.StartsWith("portaqor.jobs.", StringComparison.Ordinal))
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "type" && tag.Value is string name && name == type)
                    measured.AddOrUpdate(instrument.Name, value, (_, other) => Math.Max(value, other));
        });
        listener.Start();

        var settings = new Dictionary<string, string?> { ["Portaqor:Paused"] = paused ? "true" : "false" };
        await using var site = await StaffSite.StartAsync(postgres, settings, database: database);
        var dashboard = await site.Product.Services.GetRequiredService<DashboardData>().ReadAsync("main", "customers", Token);
        Assert.Equal(3, dashboard.Queued);
        Assert.Equal(ready, dashboard.Ready);
        Assert.InRange(dashboard.OldestReady!.Value.TotalSeconds, oldestSeconds, oldestSeconds + 60);
        await Eventually.TrueAsync(() => measured.GetValueOrDefault("portaqor.jobs.oldest_ready") > 0);
        Assert.Equal(dashboard.Queued, measured["portaqor.jobs.queued"]);
        Assert.Equal(dashboard.Ready, measured["portaqor.jobs.ready"]);
        Assert.InRange(measured["portaqor.jobs.oldest_ready"], oldestSeconds, oldestSeconds + 60);
    }

    [Fact]
    public async Task Refusals_cover_the_current_UTC_hour_and_the_previous_23_hours()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        // Fill both sides of the window so crossing an hour during the test still gives 24 calls.
        var firstHour = await site.Source.ScalarAsync<DateTime>("SELECT date_trunc('hour', now(), 'UTC')");
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.refusal_count (hour, environment, site, reason, calls)
            SELECT $1::timestamptz + n * interval '1 hour', 'main', 'customers', 'token', 1
              FROM generate_series(-24, 2) AS n
            """, firstHour);

        var dashboard = await site.Product.Services.GetRequiredService<DashboardData>().ReadAsync("main", "customers", Token);
        var lastHour = await site.Source.ScalarAsync<DateTime>("SELECT date_trunc('hour', now(), 'UTC')");
        var group = Assert.Single(dashboard.Refusals);
        Assert.Equal(24, group.Number("calls"));
        Assert.InRange(group.Time("last_hour")!.Value, firstHour, lastHour);
    }

    [Fact]
    public async Task Dashboard_links_keep_explicit_filters_even_with_one_configured_site()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference)
            VALUES (gen_random_uuid(), 'main', 'former', 'former.site', 1, 'system', 'erp', 'W41T-0002'),
                   (gen_random_uuid(), 'former', 'customers', 'former.environment', 1, 'system', 'erp', 'W41T-0003');
            """);
        var viewer = await site.SignInAsync(StaffSite.Vik);
        const string address = "/admin/jobs?state=queued&environment=main&site=customers";
        var page = await viewer.OpenAsync("/admin?environment=main&site=customers");
        Assert.Contains(address, WebUtility.HtmlDecode(page.Text), StringComparison.Ordinal);
        var all = await viewer.OpenAsync("/admin/jobs?state=queued");
        Assert.Contains("former.site", all.Text, StringComparison.Ordinal);
        Assert.Contains("former.environment", all.Text, StringComparison.Ordinal);
        var scoped = await viewer.OpenAsync(address);
        Assert.Contains("old.type", scoped.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("former.site", scoped.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("former.environment", scoped.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_background_refresh_needs_a_current_staff_session_and_never_opens_sign_in()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var viewer = await site.SignInAsync(StaffSite.Vik);
        using var refreshed = await RefreshAsync(viewer);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Equal("no-store", refreshed.Headers.CacheControl!.ToString());
        var text = await refreshed.Content.ReadAsStringAsync(Token);
        Assert.Contains("worker-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(StoredWorld.Payload, text, StringComparison.Ordinal);
        Assert.DoesNotContain(StoredWorld.Contact.ToString("D"), text, StringComparison.Ordinal);

        using var foreign = await RefreshAsync(viewer, "https://portal.example.test");
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.DoesNotContain("worker-1", await foreign.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);

        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Vik.ObjectId);
        site.Dataverse.Unlink("systemuserroles_association", user.Id, site.Dataverse.Role("Portaqor Viewer").Id);
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(6));
        using var ended = await RefreshAsync(viewer);
        Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Null(ended.Headers.Location);
        Assert.Empty(await ended.Content.ReadAsStringAsync(Token));
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));

        async Task<HttpResponseMessage> RefreshAsync(StaffBrowser browser, string? origin = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(site.Address, "/admin"));
            request.Headers.Add("X-Portaqor-Staff", "1");
            if (origin is not null) request.Headers.Add("Origin", origin);
            return await browser.SendAsync(request);
        }
    }

    [Fact]
    public async Task Site_filters_keep_jobs_receivers_refusals_and_portal_calls_together()
    {
        await using var portal = await new FakePortal().StartAsync();
        await using var site = await StaffSite.StartAsync(postgres, options: options =>
        {
            var customers = Assert.Single(options.Sites!);
            var partners = new ProductSite("partners", customers.Dataverse, customers.Dataverse.Site("partners", DataModel.Standard), portal);
            return options with { Sites = [customers, partners] };
        });
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, run_after)
            VALUES (gen_random_uuid(), 'main', 'partners', 'later.type', 1, 'system', 'erp', 'W41T-0001', now() + interval '1 hour');
            INSERT INTO portaqor.webhook_endpoint (environment, site, name, failing_since, failures)
            VALUES ('main', 'partners', 'erp', now() - interval '1 hour', 2);
            INSERT INTO portaqor.refusal_count (hour, environment, site, reason, calls)
            VALUES (date_trunc('hour', now()), 'main', 'partners', 'token', 42),
                   (date_trunc('hour', now()) - interval '2 days', 'main', 'partners', 'token', 9);
            """);
        await CallAsync(site.Product.Site, "case.update", HttpStatusCode.OK);
        await CallAsync(site.Product.Sites[1], "case.archive", HttpStatusCode.Forbidden);
        var dashboard = site.Product.Services.GetRequiredService<DashboardData>();
        var all = await dashboard.ReadAsync(null, null, Token);
        Assert.Equal((2L, 1L, 1L, 1L), (all.Queued, all.Ready, all.Waiting, all.Running));
        Assert.Equal((1L, 8L), (all.OccupiedSlots, all.JobSlots));
        Assert.Equal(2, all.Activity.Sum(minute => minute.Requests));
        Assert.Equal(1, all.Activity.Sum(minute => minute.Rejected));

        var customers = await dashboard.ReadAsync("main", "customers", Token);
        Assert.Equal((1L, 1L, 1L, 1L), (customers.Queued, customers.Ready, customers.Waiting, customers.Running));
        Assert.NotNull(customers.OldestReady);
        Assert.Equal(1, customers.UnsupportedJobs);
        Assert.Equal(1, customers.PausedReceivers);
        Assert.Contains(customers.Signals, signal => signal.Critical && signal.Link == "#queue");
        Assert.Contains(customers.Signals, signal => signal.Critical && signal.Link == "#instances");
        Assert.Contains(customers.Signals, signal => signal.Critical && signal.Link == "/admin/webhooks#receivers");
        Assert.Equal(1234, Assert.Single(customers.Refusals).Number("calls"));
        Assert.Equal(1, customers.Activity.Sum(minute => minute.Requests));
        Assert.Equal(0, customers.Activity.Sum(minute => minute.Rejected));

        var partners = await dashboard.ReadAsync(null, "partners", Token);
        Assert.Equal((1L, 0L, 0L, 0L), (partners.Queued, partners.Ready, partners.Waiting, partners.Running));
        Assert.Null(partners.OldestReady);
        Assert.Equal(0, partners.PausedReceivers);
        Assert.Equal(1, partners.FailingReceivers);
        Assert.DoesNotContain(partners.Signals, signal => signal.Critical && signal.Link == "/admin/webhooks#receivers");
        Assert.Equal(42, Assert.Single(partners.Refusals).Number("calls"));
        Assert.Equal(1, partners.Activity.Sum(minute => minute.Rejected));

        var viewer = await site.SignInAsync(StaffSite.Vik);
        var page = (await viewer.OpenAsync("/admin?environment=main&site=customers")).Text;
        Assert.Contains("old.type", page, StringComparison.Ordinal);
        Assert.DoesNotContain("later.type", page, StringComparison.Ordinal);
        Assert.Contains("/admin/jobs?state=running&environment=main&site=customers", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        var invalid = await viewer.OpenAsync("/admin?site=missing");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        Assert.DoesNotContain("old.type", invalid.Text, StringComparison.Ordinal);

        async Task CallAsync(ProductSite target, string operation, HttpStatusCode expected)
        {
            using var client = site.Product.Client(StoredWorld.Contact, target);
            client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var response = await client.PostAsJsonAsync(new Uri($"/v1/{target.Name}/operations/{operation}", UriKind.Relative), new { text = StoredWorld.Payload }, Token);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Fact]
    public async Task Event_polls_and_notification_calls_count_as_completed_portal_requests()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await EchoWorld.IsReadingAsync(site.Product);
        using var client = site.Product.Client(StoredWorld.Contact);
        using var poll = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/events") { Content = JsonContent.Create(new { notices = true }) };
        poll.Headers.Accept.ParseAdd("application/json");
        using var events = await client.SendAsync(poll, Token);
        Assert.Equal(HttpStatusCode.OK, events.StatusCode);
        using var notices = await client.PostAsJsonAsync("/v1/customers/notifications", new { acknowledge = new[] { Guid.Empty } }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, notices.StatusCode);

        var dashboard = site.Product.Services.GetRequiredService<DashboardData>();
        var snapshot = await dashboard.ReadAsync("main", "customers", Token);
        Assert.Equal(2, snapshot.Activity.Sum(minute => minute.Requests));
        Assert.Equal(1, snapshot.Activity.Sum(minute => minute.Rejected));
    }

    [Fact]
    public async Task Two_tabs_following_a_job_count_as_one_contact_until_the_last_tab_closes()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await EchoWorld.IsReadingAsync(site.Product);
        await StoredWorld.AddAsync(site.Source);
        var dashboard = site.Product.Services.GetRequiredService<DashboardData>();
        using var client = site.Product.Client(StoredWorld.Contact);
        var follow = new { jobs = new[] { StoredWorld.Running } };
        await using (var first = await PageStream.OpenAsync(client, "customers", follow))
        {
            await first.UntilAsync("ready");
            await using (var second = await PageStream.OpenAsync(client, "customers", follow))
            {
                await second.UntilAsync("ready");
                await CountsAsync(1, 2);
            }

            await CountsAsync(1, 1);
        }

        await CountsAsync(0, 0);

        Task CountsAsync(int contacts, int streams) => Eventually.PassesAsync(async () =>
        {
            var snapshot = await dashboard.ReadAsync("main", "customers", Token);
            Assert.Equal(contacts, snapshot.Contacts);
            Assert.Equal(streams, snapshot.Streams);
            Assert.Equal(0, snapshot.Activity.Sum(minute => minute.Requests));
        });
    }
}
