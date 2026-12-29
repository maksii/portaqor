using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>What the overview says about all instances together, and what staff see of live scopes.</summary>
public sealed partial class StaffOverviewTests(PostgresFixture postgres)
{
    // An instance tells its numbers every 15 seconds.
    private static readonly TimeSpan OneReport = TimeSpan.FromSeconds(40);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_instances_show_the_same_totals_and_a_clean_stop_loses_no_request()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var first = site.Product;
        await EchoWorld.IsReadingAsync(first);
        await using (var second = await first.StartAnotherAsync())
        {
            await EchoWorld.IsReadingAsync(second);
            using var client = second.Client(StoredWorld.Contact);
            await using var stream = await PageStream.OpenAsync(client, "customers", new { notices = true });
            await stream.UntilAsync("ready");
            await CallAsync(first, 1);
            await CallAsync(second, 3);

            await Eventually.PassesAsync(async () =>
            {
                foreach (var instance in new[] { first, second })
                {
                    var data = await ReadAsync(instance);
                    Assert.Equal((1L, 1L, 4L), (data.Contacts, data.Streams, data.Activity.Sum(minute => minute.Requests)));
                    // Whoever wants to know which one has how much, looks at the instances.
                    Assert.Equal((2, 1L, 1L), (data.Reporting, data.Shares[Id(first)].Requests, data.Shares[Id(second)].Streams!.Value));
                    Assert.Equal(3, data.Shares[Id(second)].Requests);
                }
            }, OneReport);
            var browser = await site.SignInAsync(StaffSite.Vik);
            var other = site.Browser(second);
            other.Session = browser.Session;
            foreach (var page in new[] { await browser.OpenAsync("/admin"), await other.OpenAsync("/admin") })
            {
                Assert.Equal(["1", "1"], Tiles().Matches(page.Text).Select(match => match.Groups[1].Value));
                Assert.Contains("on 2 instances", page.Text, StringComparison.Ordinal);
            }

            // Still counted by nobody else, because the last report is older.
            await CallAsync(second, 1);
            await second.StopAsync();
        }

        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.instance WHERE stopped_at IS NOT NULL"));

        // What all share is read every five seconds.
        await Eventually.PassesAsync(async () =>
        {
            var after = await ReadAsync(first);
            Assert.Equal((0L, 5L), (after.Streams, after.Activity.Sum(minute => minute.Requests)));
            Assert.DoesNotContain(after.Signals, signal => signal.Link == "#instances");
        });
    }

    [Fact]
    public async Task A_lost_instance_is_named_for_an_hour_and_a_stopped_one_is_not()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.instance (id, name, version, host_version, roles, job_slots, started_at, seen_at, stopped_at)
            VALUES ($1, 'killed-1', '1.1.2', '7.4.0', '{Api}', 0, now() - interval '1 day', now() - interval '5 minutes', NULL),
                   (gen_random_uuid(), 'stopped-1', '1.1.2', '7.3.0', '{Api}', 0, now() - interval '1 day', now() - interval '5 minutes', now() - interval '5 minutes'),
                   (gen_random_uuid(), 'killed-0', '1.1.2', NULL, '{Api}', 0, now() - interval '1 day', now() - interval '2 hours', NULL)
            """, StoredWorld.Id(91));

        var signal = Assert.Single((await ReadAsync(site.Product)).Signals, signal => signal.Link == "#instances");
        Assert.Equal("Instance lost: killed-1 00000091", signal.Title);
        Assert.False(signal.Critical);
        var page = (await (await site.SignInAsync(StaffSite.Vik)).OpenAsync("/admin")).Text;
        Assert.Contains("Needs review", page, StringComparison.Ordinal);
        // Two builds of the application with one version of Portaqor.
        Assert.Contains("7.4.0", page, StringComparison.Ordinal);
        Assert.Contains("7.3.0", page, StringComparison.Ordinal);
        Assert.Contains("Portaqor", page, StringComparison.Ordinal);

        await site.Source.ExecuteAsync("UPDATE portaqor.instance SET seen_at = now() - interval '61 minutes' WHERE name = 'killed-1'");
        await Eventually.PassesAsync(async () => Assert.DoesNotContain((await ReadAsync(site.Product)).Signals, signal => signal.Link == "#instances"));
    }

    [Fact]
    public async Task An_instance_of_an_older_version_reports_nothing_and_that_is_no_fault()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await EchoWorld.IsReadingAsync(site.Product);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.instance (id, name, version, roles, job_slots, started_at) VALUES ($1, 'old-1', '1.1.1', '{Api}', 0, now() - interval '1 day')
            """, StoredWorld.Id(91));

        var data = await ReadAsync(site.Product);

        Assert.Equal((0L, false, 1), (data.Streams, data.Delayed, data.Reporting));
        Assert.False(data.Shares.ContainsKey(StoredWorld.Id(91)));
        Assert.Empty(data.Signals);
    }

    [Fact]
    public async Task A_service_that_fails_is_a_signal_until_it_answers_again()
    {
        var status = StatusCodes.Status503ServiceUnavailable;
        await using var erp = WebApplication.CreateSlimBuilder().Build();
        erp.Urls.Add("http://127.0.0.1:0");
        erp.MapGet("/orders", () => Results.StatusCode(Volatile.Read(ref status)));
        await erp.StartAsync(Token);
        await using var site = await StaffSite.StartAsync(
            postgres,
            new Dictionary<string, string?> { ["Portaqor:Services:erp:Url"] = erp.Urls.Single() + "/", ["Portaqor:Services:erp:AllowedNetworks:0"] = "127.0.0.0/8" },
            register: portaqor => portaqor.Service("erp", ServiceSignIn.None()).Operation<None, None>("order.ask").WithoutRecord("A sample.").Allow(Rule.SignedIn())
                .Handle(async (context, _, token) =>
                {
                    using var answer = await context.Service("erp").GetAsync(new Uri("orders", UriKind.Relative), token);
                    return None.Value;
                }));
        var before = await ReadAsync(site.Product);
        Assert.Equal((0L, false), (Assert.Single(before.Services).Calls, before.Services[0].IsFailing));
        Assert.Contains("Not called", (await (await site.SignInAsync(StaffSite.Vik)).OpenAsync("/admin")).Text, StringComparison.Ordinal);

        await CallAsync(site.Product, 2, "order.ask", new { }, HttpStatusCode.ServiceUnavailable);
        var failing = await ReadAsync(site.Product);
        Assert.Contains(failing.Signals, signal => signal is { Critical: true, Title: "Service erp fails", Link: "#connections" });
        Assert.True(failing.Services[0] is { IsFailing: true, Calls: >= 2 } service && service.Failures == service.Calls, $"{failing.Services[0]}");

        Volatile.Write(ref status, StatusCodes.Status200OK);
        await CallAsync(site.Product, 1, "order.ask", new { });
        var works = await ReadAsync(site.Product);
        Assert.DoesNotContain(works.Signals, signal => signal.Link == "#connections");
        Assert.True(works.Services[0].Failures > 0 && works.Services[0].Calls > works.Services[0].Failures);
    }

    [Fact]
    public async Task Notices_about_unused_tables_do_not_ask_for_a_review()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await EchoWorld.IsReadingAsync(site.Product);
        var (notices, target) = (site.Product.Services.GetRequiredService<Notices>(), site.Product.Services.GetRequiredService<SiteRegistry>().Find("customers")!);
        foreach (var source in notices.Current.Select(notice => notice.Source).Distinct().ToList()) notices.Set(source, [], null);
        notices.Set("permissions/customers", [], target.Environment, target, [.. Enumerable.Range(1, 40).Select(number => $"The permission 'unused {number}' is ignored.")]);
        var viewer = await site.SignInAsync(StaffSite.Vik);

        var page = (await viewer.OpenAsync("/admin")).Text;
        Assert.Contains("No issues detected", page, StringComparison.Ordinal);
        Assert.Contains("40 notices about tables that no registration uses", page, StringComparison.Ordinal);
        Assert.Contains("&#x27;unused 40&#x27;", page, StringComparison.Ordinal);

        notices.Set("permissions/customers", ["The permission 'used' is ignored."], target.Environment, target);
        Assert.Contains("Needs review", (await viewer.OpenAsync("/admin")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Viewers_and_shared_state_are_counted_without_a_name_or_a_value()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
            VALUES ('main', 'customers', 'presence', 'case/1', $1, $2, now() + interval '30 seconds'),
                   ('main', 'customers', 'presence', 'case/1', $1, $3, now() + interval '30 seconds'),
                   ('main', 'customers', 'presence', 'case/1', $3, $2, now() + interval '30 seconds'),
                   ('main', 'customers', 'presence', 'case/1', $4, $2, now() - interval '1 second'),
                   ('main', 'customers', 'form', 'only viewers', $1, $2, now() + interval '30 seconds')
            """, StoredWorld.Contact, StoredWorld.Id(1), StoredWorld.Id(2), StoredWorld.Id(3));
        var page = (await (await site.SignInAsync(StaffSite.Vik)).OpenAsync("/admin/temporary")).Text;
        var scopes = page[page.IndexOf("id=\"scopes\"", StringComparison.Ordinal)..];

        // A contact on two instances is one viewer, and whoever left is none.
        Assert.Matches("case/1.*?>2<.*?>1<.*?only viewers.*?>1<", scopes.ReplaceLineEndings(""));
        Assert.DoesNotContain(StoredWorld.Payload, page, StringComparison.Ordinal);
        Assert.DoesNotContain(StoredWorld.Contact.ToString("D"), scopes, StringComparison.Ordinal);
        Assert.DoesNotContain("system:erp", scopes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_running_job_whose_lease_has_expired_looks_different()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var viewer = await site.SignInAsync(StaffSite.Vik);
        string[] places = ["/admin/jobs?state=running", $"/admin/jobs/{StoredWorld.Running}", "/admin/reference?number=RVNN-1NG1"];
        foreach (var place in places) Assert.DoesNotContain("Lease expired", (await viewer.OpenAsync(place)).Text, StringComparison.Ordinal);
        Assert.Equal(0, (await ReadAsync(site.Product)).ExpiredLeases);

        await site.Source.ExecuteAsync("UPDATE portaqor.job SET lease_until = now() - interval '2 minutes' WHERE id = $1", StoredWorld.Running);

        foreach (var place in places) Assert.True((await viewer.OpenAsync(place)).Text.Contains("Lease expired", StringComparison.Ordinal), place);
        await Eventually.PassesAsync(async () =>
        {
            var data = await ReadAsync(site.Product);
            Assert.Equal(1, data.ExpiredLeases);
            Assert.Contains(data.Signals, signal => signal.Title == "Running job without a worker");
        });
    }

    private static Guid Id(Product product) => product.Services.GetRequiredService<IInstance>().Id;

    private static Task<DashboardSnapshot> ReadAsync(Product product) => product.Services.GetRequiredService<DashboardData>().ReadAsync(null, null, Token);

    private static async Task CallAsync(Product product, int times, string operation = "case.update", object? input = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var client = product.Client(StoredWorld.Contact);
        for (var call = 0; call < times; call++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/operations/{operation}") { Content = JsonContent.Create(input ?? new { text = "x" }) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [GeneratedRegex("<dd id=\"(?:contacts|streams)\"[^>]*>\\s*(?:<[^>]*>)*([0-9]+)")]
    private static partial Regex Tiles();
}
