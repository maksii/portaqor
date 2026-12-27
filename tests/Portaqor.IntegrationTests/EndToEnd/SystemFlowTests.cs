using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>Other systems, schedules, and what staff see of all that.</summary>
public sealed class SystemFlowTests(PostgresFixture postgres)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_signed_webhook_of_the_erp_system_changes_the_order_and_the_page()
    {
        await using var world = await StartAsync(postgres);
        await using var page = await world.OpenAsync(Bram, orders: [FirstOrder]);
        const string Body = """{"number":"SO-1001","on":"2026-12-01T08:00:00Z"}""";

        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(world, "m-1", Body, Body.Replace("1001", "1002", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(world, "m-1", Body, Body));
        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(world, "m-1", Body, Body));

        await page.ShowsAsync($$"""changed {"scope":"order","key":"{{FirstOrder}}"}""");
        Assert.Equal((int)OrderStatus.Shipped, Convert.ToInt32(world.Dataverse.Find("smp_order", FirstOrder)!["smp_status"], CultureInfo.InvariantCulture));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type NOT LIKE 'catchup:%'"));
    }

    [Fact]
    public async Task A_change_of_a_case_is_told_to_the_receiver_until_it_answers()
    {
        await using var world = await StartAsync(postgres);
        world.Receiver.Script.Next(Reply.Status(500), Reply.Drop());
        var version = (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Json.GetProperty("@version").GetString();

        Assert.Equal("409 conflict", (await world.RunAsync(Ada, "case.update", new { caseId = OfAda, title = "x", description = "", version = "W/\"1\"" })).Outcome);
        Assert.Equal(200, (await world.RunAsync(Ada, "case.update", new { caseId = OfAda, title = "Pump runs", description = "", version })).Status);
        // The product waits longer after each failure. Here the time of the next attempt is brought forward.
        await Eventually.TrueAsync(async () =>
        {
            await world.ScalarAsync<int>("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued' AND run_after > now()");
            return world.Receiver.Requests.Count == 3 && await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE job_type NOT LIKE 'catchup:%'") == "succeeded";
        });

        // The refused change has told nobody.
        Assert.Single(world.Receiver.Requests.Select(request => request.Headers["webhook-id"]).Distinct());
        var request = world.Receiver.Requests[^1];
        Assert.Equal(Sign(request.Headers["webhook-id"], request.Headers["webhook-timestamp"], request.Text), request.Headers["webhook-signature"]);
        var body = JsonElement.Parse(request.Text);
        Assert.Equal(("case.changed", OfAda), (body.GetProperty("type").GetString(), body.GetProperty("data").GetProperty("caseId").GetGuid()));
    }

    [Fact]
    public async Task A_schedule_closes_the_shipped_orders()
    {
        await using var world = await StartAsync(postgres);
        await using var page = await world.OpenAsync(Bram, orders: [FirstOrder]);
        world.Dataverse.Update("smp_order", FirstOrder, new { smp_status = (int)OrderStatus.Shipped });
        var open = world.Dataverse.Add("smp_order", new { smp_number = "SO-1002", smp_status = (int)OrderStatus.Open });
        using var staff = await world.SignInStaffAsync();

        await Eventually.PassesAsync(async () => Assert.Equal(HttpStatusCode.OK, (await staff.PostAsync("/admin/api/schedules/close-orders/run")).Status));

        await Eventually.PassesAsync(async () => Assert.Equal(
            "schedule close-orders succeeded", await world.ScalarAsync<string>("SELECT concat_ws(' ', originator_kind, originator_name, state) FROM portaqor.job WHERE job_type = 'orders.close'")));
        Assert.Equal((OrderStatus.Closed, OrderStatus.Open), (StatusOf(FirstOrder), StatusOf(open)));
        await page.ShowsAsync($$"""changed {"scope":"order","key":"{{FirstOrder}}"}""");
        Assert.Equal(100, await world.ScalarAsync<int>("SELECT percent::int FROM portaqor.job WHERE job_type = 'orders.close'"));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation LIKE '%schedule.run'"));

        OrderStatus StatusOf(Guid order) => (OrderStatus)Convert.ToInt32(world.Dataverse.Find("smp_order", order)!["smp_status"], CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task A_due_schedule_changes_shipped_orders_and_records_its_next_run_without_staff()
    {
        await using var world = await StartAsync(postgres);
        await using var page = await world.OpenAsync(Bram, orders: [FirstOrder]);
        world.Dataverse.Update("smp_order", FirstOrder, new { smp_status = (int)OrderStatus.Shipped });
        // A second worker sees the overdue occurrence on registration. No request starts the job.
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<int>(
            "UPDATE portaqor.schedule SET next_due_at = date_trunc('minute', now()) - interval '1 minute' WHERE name = 'close-orders' RETURNING 1")));
        await world.AddInstanceAsync();
        await page.ShowsAsync($$"""changed {"scope":"order","key":"{{FirstOrder}}"}""");
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await world.ScalarAsync<long>("""
            SELECT count(*) FROM portaqor.schedule s
              JOIN portaqor.schedule_run r ON s.last_job_id = r.job_id AND r.outcome = 'started'
              JOIN portaqor.job j ON j.id = r.job_id AND j.state = 'succeeded'
              JOIN portaqor.audit_entry a ON a.job_id = j.id AND a.outcome = 'succeeded'
             WHERE s.name = 'close-orders' AND s.next_due_at > now() AND j.environment = 'main' AND j.site = 'customers'
               AND j.originator_kind = 'schedule' AND j.originator_name = s.name AND j.result->>'orders' = '1'
               AND (j.context->'schedule'->>'dueAt')::timestamptz = r.due_at
            """)));
        Assert.Equal((int)OrderStatus.Closed, Convert.ToInt32(world.Dataverse.Find("smp_order", FirstOrder)!["smp_status"], CultureInfo.InvariantCulture));
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE operation LIKE '%schedule.run'"));
    }

    [Fact]
    public async Task Repeating_an_interrupted_close_notifies_the_page_without_writing_the_order_twice()
    {
        await using var world = await StartAsync(postgres);
        await using var page = await world.OpenAsync(Bram, orders: [FirstOrder]);
        world.Dataverse.Update("smp_order", FirstOrder, new { smp_status = (int)OrderStatus.Shipped });
        world.Dataverse.Requests.Clear();
        // Dataverse has accepted the update but the transaction that stores its step and notification fails.
        await world.ScalarAsync<int>("""
            CREATE FUNCTION fail_first_step() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.name = 'close-0' AND NEW.attempt = 1 THEN RAISE EXCEPTION 'Step interrupted'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER interrupt BEFORE INSERT ON portaqor.job_step FOR EACH ROW EXECUTE FUNCTION fail_first_step();
            """);
        using var staff = await world.SignInStaffAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(HttpStatusCode.OK, (await staff.PostAsync("/admin/api/schedules/close-orders/run")).Status));
        await Eventually.TrueAsync(async () =>
        {
            await world.ScalarAsync<int>("UPDATE portaqor.job SET run_after = now() WHERE job_type = 'orders.close' AND state = 'queued' AND attempt = 1");
            return await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'orders.close'") == "succeeded";
        });

        Assert.Equal(2, await world.ScalarAsync<int>("SELECT attempt FROM portaqor.job WHERE job_type = 'orders.close'"));
        Assert.Equal(1, await world.ScalarAsync<int>("SELECT (result->>'orders')::int FROM portaqor.job WHERE job_type = 'orders.close'"));
        Assert.Single(world.Dataverse.Requests.Writes, write => write.DecodedAddress.Contains("smp_orders", StringComparison.Ordinal));
        await page.ShowsAsync($$"""changed {"scope":"order","key":"{{FirstOrder}}"}""");
    }

    [Fact]
    public async Task Staff_find_a_refused_call_and_a_change_by_the_number_on_the_page()
    {
        await using var world = await StartAsync(postgres);
        var refused = await world.RunAsync(Ada, "case.delete", new { caseId = OfCleo });
        var created = await world.RunAsync(Ada, "case.create", new { title = "Marked title", description = "" });
        var reference = await world.ScalarAsync<string>("SELECT reference FROM portaqor.audit_entry WHERE outcome = 'succeeded' AND operation LIKE '%case.create'");
        using var staff = await world.SignInStaffAsync();

        // The outcome is stored after the log lines, so the page can show the call a moment earlier.
        var problem = await ReadAsync($"/admin/reference?number={refused.Reference}", ">Denied<");
        Assert.Contains("operation case.delete", problem, StringComparison.Ordinal);
        Assert.Contains($"{Ada}", problem, StringComparison.Ordinal);
        Assert.Contains($"{OfCleo}", problem, StringComparison.Ordinal);

        var change = await ReadAsync($"/admin/reference?number={reference}", "operation case.create");
        Assert.Contains($"{Ada}", change, StringComparison.Ordinal);
        Assert.DoesNotContain("Marked title", change, StringComparison.Ordinal);
        Assert.True(created.Status == 200, created.Text);

        // The entries are written shortly after the answer.
        async Task<string> ReadAsync(string address, string expected)
        {
            var text = "";
            await Eventually.TrueAsync(async () => (text = (await staff.OpenAsync(address)).Text).Contains(expected, StringComparison.Ordinal), what: expected);
            return text;
        }
    }

    /// <summary>As the ERP system sends it, in the format of Standard Webhooks.</summary>
    private static async Task<HttpStatusCode> SendAsync(DeskWorld world, string id, string signed, string body)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(world.First.Url, "/v1/hooks/erp/order.shipped")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", time);
        request.Headers.Add("webhook-signature", Sign(id, time, signed));
        using var response = await Http.SendAsync(request, Token);
        return response.StatusCode;
    }
}
