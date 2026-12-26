using System.Globalization;
using System.Text;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.Outages;

/// <summary>What the tests of outages ask of the sample system: pages, another system, and the health of an instance.</summary>
internal static class OutageDesk
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>These tests ask far more often than a person does, and it is not the limit of a contact that they look at.</summary>
    public static Dictionary<string, string?> ManyCalls() => new()
    {
        ["Portaqor:Limits:PerMinute"] = "10000",
        ["Portaqor:Callers:erp:PerMinute"] = "10000",
    };

    public static Task<PageAnswer> ReadCaseAsync(this DeskWorld world, Product? on = null) => world.RunAsync(Ada, "case.read", new { id = OfAda }, on: on);

    public static Task<PageAnswer> CreateCaseAsync(this DeskWorld world, string title, Product? on = null, string? key = null) =>
        world.RunAsync(Ada, "case.create", new { title, description = "" }, key, on: on);

    /// <summary>Changes Ada's case, which tells open pages and the ERP system.</summary>
    public static async Task<PageAnswer> ChangeCaseAsync(this DeskWorld world, string title)
    {
        var version = (await world.ReadCaseAsync()).Json.GetProperty("@version").GetString();
        return await world.RunAsync(Ada, "case.update", new { caseId = OfAda, title, description = "", version });
    }

    public static Task<PageAnswer> AskStatusAsync(this DeskWorld world, Product? on = null) =>
        world.RunAsync(null, "case.status", new { caseNumber = "C-1001", postcode = "90101", captcha = "person" }, on: on);

    public static Task<PageAnswer> ImportAsync(this DeskWorld world, string number) =>
        world.RunAsync(Ada, "case.comment", new { caseId = OfAda, text = number });

    /// <summary>The ERP system says that an order was shipped. Returns the status of the answer and its <c>Retry-After</c>.</summary>
    public static async Task<(int Status, bool HasRetryAfter)> ShipAsync(this DeskWorld world, string number, Product? on = null)
    {
        var body = $$$"""{"number":"{{{number}}}","on":"2026-12-24T10:00:00Z"}""";
        var id = "msg-" + number;
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri((on ?? world.First).Url, "/v1/hooks/erp/order.shipped"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", time);
        request.Headers.Add("webhook-signature", Sign(id, time, body));
        using var response = await Http.SendAsync(request, Token);
        return ((int)response.StatusCode, response.Headers.RetryAfter is not null);
    }

    public static async Task<(int Status, string Body)> HealthAsync(Product on, string path = "dependencies")
    {
        using var response = await Http.GetAsync(new Uri(on.Url, $"/health/{path}"), Token);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(Token));
    }

    /// <summary>For the message of a failed test: what the jobs are doing.</summary>
    public static async Task<string> JobsAsync(this DeskWorld world) => await world.ScalarAsync<string>("""
        SELECT string_agg(format('%s %s attempt=%s failures=%s deferrals=%s error=%s runs in %s s', job_type, state, attempt, failures, deferrals, error_code,
                                 round(extract(epoch FROM run_after - now()))), E'\n' ORDER BY created_at)
          FROM portaqor.job
        """) ?? "no jobs";

    public static Task ShippedAsync(this DeskWorld world, string number, TimeSpan within) => Eventually.TrueAsync(
        () => world.Dataverse.Rows("smp_order").Any(row => (string?)row["smp_number"] == number), within, $"order {number} in Dataverse");
}
