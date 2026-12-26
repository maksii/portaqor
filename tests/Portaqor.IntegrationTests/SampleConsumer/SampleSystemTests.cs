using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>The other systems of the sample: the ERP system in both directions, and the webhooks of both Dataverse organizations.</summary>
[Collection(MirageGroup.Name)]
public sealed class SampleSystemTests(PostgresFixture postgres, MirageFixture mirage)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_long_job_on_a_case_reports_each_of_its_checks()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var host = await SampleHost.StartAsync(postgres, environment);
        var created = await host.RunAsync("ada", "customers", "case.create", new { title = "Yearly check", description = "" });
        var caseId = created.Json.GetProperty("id").GetGuid();

        var started = await host.StartJobAsync("ada", "customers", "case.checklist", new { caseId, checks = 3, seconds = 1 });
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Text);
        var job = await host.WaitForJobAsync("ada", "customers", started.Json.GetProperty("id").GetString()!, ["succeeded", "failed"]);
        Assert.Equal("succeeded", job.GetProperty("state").GetString());
        Assert.Equal("3 of 3 checks", job.GetProperty("step").GetString());
        // Somebody of another account may not start it on this case.
        Assert.Equal("403 denied", (await host.StartJobAsync("jonas", "suppliers", "case.checklist", new { caseId, checks = 1, seconds = 0 })).Outcome);
    }

    [Fact]
    public async Task The_erp_system_decides_who_sees_a_price()
    {
        var environment = await mirage.EnvironmentAsync();
        using var client = environment.Client("setup");
        var accounts = await client.GetFromJsonAsync<JsonElement>(new Uri("accounts?$filter=name eq 'Fernhollow South'&$select=accountid", UriKind.Relative), Token);
        var south = accounts.GetProperty("value")[0].GetProperty("accountid").GetString();
        await using var host = await SampleHost.StartAsync(postgres, environment, new Dictionary<string, string?> { ["Sample:FakeErp:NoPricesFor:0"] = south });

        // Both may read their order. The ERP system releases the prices of North and not of South.
        var north = Assert.Single(await host.RowsAsync("smp_orders?$filter=smp_number eq 'SO-1001'&$select=smp_orderid")).GetProperty("smp_orderid").GetGuid();
        var ofSouth = Assert.Single(await host.RowsAsync("smp_orders?$filter=smp_number eq 'SO-1003'&$select=smp_orderid")).GetProperty("smp_orderid").GetGuid();
        var price = await host.RunAsync("ada", "customers", "order.price", new { orderId = north });
        Assert.True(price.Status == HttpStatusCode.OK, price.Text);
        Assert.True(price.Json.GetProperty("amount").GetDecimal() > 0);
        Assert.Equal("403 denied", (await host.RunAsync("jonas", "suppliers", "order.price", new { orderId = ofSouth })).Outcome);
        // And the rule of the portal still applies: an order of another account is not even asked about.
        Assert.Equal("403 denied", (await host.RunAsync("ada", "customers", "order.price", new { orderId = ofSouth })).Outcome);

        // The stand-in refuses calls without its key, and webhooks without their signature.
        using var outside = new HttpClient { BaseAddress = host.Url };
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync(new Uri("/fake-erp/received", UriKind.Relative), Token)).StatusCode);
        using var unsigned = JsonContent.Create(new { type = "case.changed" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.PostAsync(new Uri("/fake-erp/webhooks", UriKind.Relative), unsigned, Token)).StatusCode);
    }

    [Fact]
    public async Task A_changed_case_reaches_the_erp_system_as_a_signed_webhook_and_a_shipment_reaches_dataverse()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());
        var list = await host.RunAsync("ada", "customers", "case.list", new { search = "Pump" });
        var id = list.Json.GetProperty("items")[0].GetProperty("smp_caseid").GetGuid();
        var version = (await host.RunAsync("ada", "customers", "case.read", new { id })).Json.GetProperty("@version").GetString();
        Assert.Equal("200", (await host.RunAsync("ada", "customers", "case.update", new { caseId = id, title = "Pump does not start", description = "Again", version })).Outcome);

        // The fake system keeps only what passed its check of the signature.
        await Eventually.TrueAsync(async () => (await host.ErpReceivedAsync()).Any(call => call.StartsWith("webhook ", StringComparison.Ordinal) && call.Contains(id.ToString("D"), StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30), "the outgoing webhook");

        await SendShippedAsync(host, "SO-1001", "msg-1");
        await Eventually.TrueAsync(async () => await ShippedAsync(host, "SO-1001"), TimeSpan.FromSeconds(60), "the order to be shipped");
    }

    [Fact]
    public async Task The_webhooks_of_both_organizations_reach_their_callers()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var host = await SampleHost.StartAsync(postgres, environment);
        foreach (var organization in environment.Organizations.Keys) await environment.AddSampleWebhooksAsync(host.Url, organization);

        foreach (var (organization, number) in new[] { ("main", "C-1001"), ("second", "C-1101") })
        {
            var row = Assert.Single(await host.RowsAsync($"smp_cases?$filter=smp_number eq '{number}'&$select=smp_caseid", organization)).GetProperty("smp_caseid").GetGuid();
            using var client = environment.Client("setup", organization);
            using var changed = await client.PatchAsJsonAsync(new Uri($"smp_cases({row:D})", UriKind.Relative), new { smp_title = "Changed by staff" }, Token);
            changed.EnsureSuccessStatusCode();
        }

        // A web role of a contact is a link between rows: the event for it forgets what was remembered about access.
        await environment.GrantAsync("cleo", "customers", "Case Reader");

        await Eventually.TrueAsync(async () => (await HandledAsync(host.Database)).IsSupersetOf(["dataverse case-changed succeeded", "dataverse-second case-changed succeeded", "dataverse roles-changed succeeded"]),
            TimeSpan.FromSeconds(90), "the webhooks of both organizations");
    }

    [Fact]
    public async Task Each_organization_has_its_own_schedule_and_catch_up()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());
        await using var connection = new NpgsqlConnection(host.Database);
        await connection.OpenAsync(Token);

        await Eventually.TrueAsync(async () => (await NamesAsync(connection, "SELECT name || ' ' || environment FROM portaqor.schedule"))
            .IsSupersetOf(["close-orders main", "close-orders-second second", "catchup:orders main", "catchup:orders-second second"]), TimeSpan.FromSeconds(60), "the plans of both organizations");
        // A catch-up first runs at a quarter of the hour. It is due now, so that the test does not wait for one.
        await using (var due = new NpgsqlCommand("UPDATE portaqor.schedule SET next_due_at = clock_timestamp() WHERE name LIKE 'catchup:%'", connection))
            await due.ExecuteNonQueryAsync(Token);
        await Eventually.TrueAsync(async () => (await NamesAsync(connection, "SELECT name || ' ' || environment FROM portaqor.catch_up"))
            .IsSupersetOf(["orders main", "orders-second second"]), TimeSpan.FromSeconds(90), "both catch-ups");
    }

    [Fact]
    public async Task A_cloud_flow_writes_a_note_on_a_case_when_its_key_is_configured()
    {
        var hash = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SampleHost.WebhookKey)))}";
        var environment = await mirage.EnvironmentAsync();

        // Without the setting the host starts, as in every other test, and there is no such caller.
        await using (var without = await SampleHost.StartAsync(postgres, environment))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SendNoteAsync(without, Guid.NewGuid(), "note-0"));
        }

        await using var host = await SampleHost.StartAsync(postgres, environment, new Dictionary<string, string?> { ["Portaqor:Callers:flow:KeyHashes:0"] = hash });
        var id = Assert.Single(await host.RowsAsync("smp_cases?$filter=smp_number eq 'C-1001'&$select=smp_caseid")).GetProperty("smp_caseid").GetGuid();

        // A flow sends an event again after a lost answer.
        Assert.Equal(HttpStatusCode.Accepted, await SendNoteAsync(host, id, "note-1"));
        Assert.Equal(HttpStatusCode.Accepted, await SendNoteAsync(host, id, "note-1"));

        await Eventually.TrueAsync(async () => (await HandledAsync(host.Database)).Contains("flow case.note succeeded"), TimeSpan.FromSeconds(60), "the note");
        var note = Assert.Single(await host.RowsAsync($"smp_comments?$filter=_smp_caseid_value eq {id:D} and smp_text eq 'From a flow'&$select=smp_text"));
        Assert.Equal("From a flow", note.GetProperty("smp_text").GetString());
    }

    private static async Task<HttpStatusCode> SendNoteAsync(SampleHost host, Guid caseId, string eventId)
    {
        using var client = new HttpClient { BaseAddress = host.Url };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/hooks/flow/case.note") { Content = JsonContent.Create(new { caseId, text = "From a flow" }) };
        request.Headers.Add("x-api-key", SampleHost.WebhookKey);
        request.Headers.Add("x-event-id", eventId);
        using var response = await client.SendAsync(request, Token);
        return response.StatusCode;
    }

    private static async Task SendShippedAsync(SampleHost host, string number, string message)
    {
        var body = JsonSerializer.Serialize(new { number, on = DateTimeOffset.UtcNow }, JsonSerializerOptions.Web);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(SampleHost.ErpSecret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{message}.{timestamp}.{body}")));
        using var client = new HttpClient { BaseAddress = host.Url };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/hooks/erp/order.shipped") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("webhook-id", message);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", $"v1,{signature}");
        using var response = await client.SendAsync(request, Token);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Token)}");
    }

    private static async Task<bool> ShippedAsync(SampleHost host, string number)
    {
        var order = Assert.Single(await host.RowsAsync($"smp_orders?$filter=smp_number eq '{number}'&$select=smp_status,smp_shippedon"));
        return order.GetProperty("smp_status").GetInt32() == 192350001 && order.GetProperty("smp_shippedon").ValueKind == JsonValueKind.String;
    }

    private static async Task<HashSet<string>> HandledAsync(string database)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Token);
        return await NamesAsync(connection, "SELECT e.caller || ' ' || e.event || ' ' || j.state FROM portaqor.incoming_event e JOIN portaqor.job j ON j.id = e.job_id WHERE e.event <> ''");
    }

    private static async Task<HashSet<string>> NamesAsync(NpgsqlConnection connection, string query)
    {
        await using var command = new NpgsqlCommand(query, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(Token)) names.Add(reader.GetString(0));
        return names;
    }
}
