using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Npgsql;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>Every change that staff can make, on something in <see cref="StoredWorld"/> where it is possible.</summary>
internal static class StaffChanges
{
    private const string NotAllowed = "Only a Portaqor administrator can make changes.";

    public static object CancelQueued { get; } = new { state = "queued", attempt = 0 };

    public static IReadOnlyList<(string Address, object? Body, string Name)> All { get; } =
    [
        ($"/admin/api/jobs/{StoredWorld.Queued}/release", new { revision = 1 }, "job.release"),
        ($"/admin/api/jobs/{StoredWorld.Queued}/cancel", CancelQueued, "job.cancel"),
        ($"/admin/api/jobs/{StoredWorld.Failed}/retry", new { revision = 1 }, "job.retry"),
        ($"/admin/api/jobs/{StoredWorld.Succeeded}/resubmit", new { revision = 1 }, "job.resubmit"),
        ("/admin/api/schedules/nightly/run", null, "schedule.run"),
        ($"/admin/api/deliveries/{StoredWorld.Delivery}/send", new { }, "webhook.send_again"),
        ("/admin/api/endpoints/customers/erp/resume", new { environment = "main" }, "webhook.resume"),
        ("/admin/api/endpoints/customers/crm/pause", new { environment = "main" }, "webhook.pause"),
        ("/admin/api/logging", new { kind = "contact", value = StoredWorld.Contact.ToString("D"), hours = "4" }, "log.detail"),
        ($"/admin/api/staff/{StoredWorld.Colleague}/end", new { reason = "Left the team, INC-7" }, "session.end"),
        ($"/admin/api/logging/{StoredWorld.Id(50)}/end", new { }, "log.end"),
        ("/admin/api/audit/export?format=csv", new { }, "audit.export"),
        ("/admin/api/problems/export?format=json", new { }, "problem.export"),
    ];

    /// <summary>Those that are too late the second time. The log can be switched on twice, and a list exported again.</summary>
    public static IEnumerable<(string Address, object? Body, string Name)> Once => All.Where(change => change.Name is not ("log.detail" or "audit.export" or "problem.export"));

    /// <summary>An administrator does each of them once.</summary>
    public static async Task SucceedAsync(IServiceProvider services, NpgsqlDataSource source, StaffBrowser browser, Guid person)
    {
        AssertComplete(services);
        foreach (var (address, body, name) in All)
        {
            var (status, message) = await browser.PostAsync(address, body);
            Assert.True(status == HttpStatusCode.OK, $"{address}: {status} {message}");
            var entry = await source.AuditAsync(name);
            Assert.Equal((person.ToString("D"), "succeeded"), (entry.Person, entry.Outcome));
        }
    }

    /// <summary>The same again is too late.</summary>
    public static async Task ConflictAsync(NpgsqlDataSource source, StaffBrowser browser, Guid person)
    {
        foreach (var (address, body, name) in Once)
        {
            var before = await source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry");
            var (status, message) = await browser.PostAsync(address, body);
            Assert.True(status == (name == "log.end" ? HttpStatusCode.NotFound : HttpStatusCode.Conflict), $"{address}: {status} {message}");
            Assert.StartsWith("Nothing was ", message, StringComparison.Ordinal);
            var entry = await source.AuditAsync(name);
            Assert.Equal((person.ToString("D"), "failed"), (entry.Person, entry.Outcome));
            Assert.Equal(before + 1, await source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry"));
        }
    }

    public static async Task RefusedToViewerAsync(IServiceProvider services, NpgsqlDataSource source, StaffBrowser browser, Guid person)
    {
        AssertComplete(services);
        var before = await StateAsync(source);
        foreach (var (address, body, name) in All)
        {
            Assert.Equal((HttpStatusCode.Forbidden, NotAllowed), await browser.PostAsync(address, body));
            var entry = await source.AuditAsync(name);
            Assert.Equal((person.ToString("D"), "denied"), (entry.Person, entry.Outcome));
            // Whether something exists is not said either.
            Assert.Equal((HttpStatusCode.Forbidden, NotAllowed), await browser.PostAsync(address.Replace("-0000-", "-0001-", StringComparison.Ordinal), new { kind = "x" }));
        }

        Assert.Equal(before, await StateAsync(source));
    }

    /// <summary>Everything that one of them can change.</summary>
    public static async Task<string> StateAsync(NpgsqlDataSource source) => (await source.ScalarAsync<string>(
        """
        SELECT concat_ws('|',
          (SELECT string_agg(j.id || j.state || j.failures || coalesce(j.cancel_requested_by, '') || j.released, ',' ORDER BY j.id) FROM portaqor.job j),
          (SELECT string_agg(d.id || d.job_id::text, ',' ORDER BY d.id) FROM portaqor.webhook_delivery d),
          (SELECT string_agg(e.name || (e.paused_at IS NULL)::text, ',') FROM portaqor.webhook_endpoint e),
          (SELECT string_agg(s.id::text, ',' ORDER BY s.id) FROM portaqor.log_switch s),
          (SELECT count(*) FROM portaqor.staff_session))
        """))!;

    /// <summary>The list above names every address below <c>/admin</c> that is not only read. A new one fails here first.</summary>
    private static void AssertComplete(IServiceProvider services)
    {
        var known = All.Select(change => change.Address).Append("/admin/api/sign-out").ToList();
        var changing = StaffPageTests.Endpoints(services).Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>() is not { HttpMethods: ["GET"] }).ToList();
        Assert.Equal(known.Count, changing.Count);
        Assert.All(changing, endpoint => Assert.Single(known, address => new TemplateMatcher(TemplateParser.Parse(endpoint.RoutePattern.RawText!.TrimStart('/')), []).TryMatch(address.Split('?')[0], [])));
    }
}
