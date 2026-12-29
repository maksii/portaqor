using System.Net.Http.Headers;
using System.Net.Http.Json;
using CrashHost;
using Npgsql;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Calls of pages through all modules as they are, over a fake Dataverse. Nothing between the page and Dataverse is a stand-in.</summary>
public sealed class WholeProductTests(PostgresFixture postgres)
{
    private readonly CaseWorld _cases = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_role_that_was_removed_stops_the_repetition_of_an_old_call()
    {
        await using var product = await _cases.StartAsync(postgres, new() { ["Portaqor:Decisions:MaxAge"] = "00:00:01" });
        await Product.WaitForChangeListenerAsync(product);
        var key = PageWorld.NewKey();
        var input = new Note(Case, "done");
        Assert.Equal("200", (await RunAsync(product.Site, product.Url, input, key)).Outcome);
        Assert.Equal("200", (await RunAsync(product.Site, product.Url, input, key)).Outcome);

        product.Site.Website.Unassign(Ada, _cases.Role);
        await Task.Delay(1100, Token);

        Assert.Equal("403 denied", (await RunAsync(product.Site, product.Url, input, key)).Outcome);
        Assert.Equal(1, WritesOf(product.Dataverse));
    }

    /// <summary>The same contact ID, email address and case ID in two organizations. Everything else about them is different.</summary>
    [Fact]
    public async Task Two_environments_share_no_right_no_limit_no_result_and_no_token()
    {
        await using var main = await new FakeDataverse("main").StartAsync();
        await using var other = await new FakeDataverse("other").StartAsync();
        await using var portal = await new FakePortal(clientId: "client-1", issuer: "customers.example.test").StartAsync();
        await using var otherPortal = await new FakePortal(clientId: "client-2", issuer: "shop.example.test").StartAsync();
        ProductSite customers = new("customers", main, main.Site("customers", DataModel.Standard), portal);
        ProductSite shop = new("shop", other, other.Site("shop", DataModel.Standard), otherPortal);
        _cases.Prepare(customers);
        _cases.Prepare(shop);
        // The role is the last one that was made, the one of the shop.
        shop.Website.Unassign(Ada, _cases.Role);
        await using var product = await Product.StartAsync(
            postgres, Registrations.Add, new ProductOptions { Sites = [customers, shop], Settings = new Dictionary<string, string?> { ["Portaqor:Limits:PerMinute"] = "5", ["Portaqor:Decisions:MaxAge"] = "00:00:01" } });
        await Product.WaitForChangeListenerAsync(product);
        var key = PageWorld.NewKey();
        var input = new Note(Case, "done");

        // Rights: what one organization allows is not remembered for the other.
        Assert.Equal("200", await OutcomeAsync(customers));
        Assert.Equal("403 denied", await OutcomeAsync(shop));
        shop.Website.Assign(Ada, _cases.Role);
        await Task.Delay(1100, Token);

        // Results: the same key with the same content works again here.
        Assert.Equal("200", await OutcomeAsync(shop));
        Assert.Equal((1, 1), (WritesOf(main), WritesOf(other)));

        // Limits: the contact has used up those of one organization.
        for (var i = 0; i < 4; i++) Assert.Equal("200", await OutcomeAsync(customers));
        Assert.Equal("429 limited", await OutcomeAsync(customers));
        Assert.Equal("200", await OutcomeAsync(shop));

        // Tokens: one portal's is nothing for the other.
        using var client = product.Client(Ada, customers);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", otherPortal.Url.GetLeftPart(UriPartial.Authority));
        using var foreign = await client.PostAsJsonAsync("/v1/shop/operations/case.note", input, Token);
        Assert.Equal(401, (int)foreign.StatusCode);

        // Every line and row says where it belongs.
        await product.StopAsync();
        Assert.All(product.Logs.Entries.Where(entry => entry.Contains("Site=shop", StringComparison.Ordinal)), entry => Assert.Contains("Environment=other", entry, StringComparison.Ordinal));
        await using var source = NpgsqlDataSource.Create(product.Database);
        await using var command = source.CreateCommand("SELECT string_agg(environment || '/' || site, ' ' ORDER BY site) FROM portaqor.request_key");
        Assert.Equal("main/customers other/shop", await command.ExecuteScalarAsync(Token));

        async Task<string> OutcomeAsync(ProductSite site) => (await RunAsync(site, product.Url, input, key)).Outcome;
    }

    [Fact]
    public async Task What_dataverse_says_never_reaches_the_page()
    {
        await using var product = await _cases.StartAsync(postgres);
        foreach (var (fault, outcome) in new (Fault, string)[]
        {
            (Fault.Error(400, "0x80040265", "MARKED-TEXT from a plugin"), "400 invalid"),
            (Fault.Error(400, "0x80040224", "MARKED-TEXT a plugin broke"), "500 failed"),
            (Fault.Error(400, "MARKED-TEXT in place of a number", "MARKED-TEXT refused", TimeSpan.Zero), "500 failed"),
            (Fault.Error(403, "0x80040220", "MARKED-TEXT principal lacks a privilege"), "403 denied"),
            (Fault.Error(412, "0x80060882", "MARKED-TEXT version"), "409 conflict"),
            (Fault.Throttled(TimeSpan.FromMinutes(2)), "503 unavailable"),
        })
        {
            product.Dataverse.Faults.Add(fault, request => request is { Table: "smp_case", Method: "PATCH" }, 1);
            var answer = await RunAsync(product.Site, product.Url, new Note(Case, "x"), PageWorld.NewKey());
            Assert.True(answer.Outcome == outcome, $"{outcome}: {answer.Text}");
            Assert.DoesNotContain("MARKED-TEXT", answer.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("0x8", answer.Text, StringComparison.Ordinal);
        }

        await product.StopAsync();
        Assert.DoesNotContain("MARKED-TEXT", product.Logs.ToString(), StringComparison.OrdinalIgnoreCase);
        await using var source = NpgsqlDataSource.Create(product.Database);
        await using var command = source.CreateCommand("SELECT string_agg(message, ' ') FROM portaqor.log_entry");
        var messages = Assert.IsType<string>(await command.ExecuteScalarAsync(Token));
        Assert.Contains("0x80040265", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("MARKED-TEXT", messages, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task No_token_key_or_input_is_anywhere_after_the_calls()
    {
        await using var product = await _cases.StartAsync(postgres);
        var token = product.Site.Portal.Token(Ada);
        var keys = new List<string>();
        foreach (var (text, address, bearer) in new[]
        {
            ("private words", "case.note", token), ("private words", "unknown", token), ("private words", "case.note", token[..^4] + "AAAA"),
            ("private words", $"case.note?access_token={token}", token), ("private words", $"case.note?code={token}", ""),
        })
        {
            using var client = product.Client();
            keys.Add(PageWorld.NewKey());
            client.DefaultRequestHeaders.Add("Idempotency-Key", keys[^1]);
            if (bearer.Length > 0) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.PostAsJsonAsync($"/v1/customers/operations/{address}", new Note(Case, text), Token);
        }

        // Everything that waits for the database is written when the product stops.
        await product.StopAsync();
        var everything = new System.Text.StringBuilder(product.Logs.ToString());
        await using var source = NpgsqlDataSource.Create(product.Database);
        await using var command = source.CreateCommand(
            """
            SELECT query_to_xml(format('SELECT * FROM %I.%I', schemaname, tablename), true, false, '')::text FROM pg_tables WHERE schemaname = 'portaqor'
            """);
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token)) everything.AppendLine(reader.GetString(0));
        foreach (var request in product.Dataverse.Requests.All) everything.AppendLine(request.ToString()).AppendJoin('\n', request.Headers);

        var written = everything.ToString();
        Assert.Contains("operation case.note", written, StringComparison.Ordinal);
        Assert.All([.. token.Split('.'), .. keys, "private words"], secret => Assert.DoesNotContain(secret, written, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_is_not_registered_costs_no_request_to_dataverse()
    {
        await using var product = await _cases.StartAsync(postgres);
        await RunAsync(product.Site, product.Url, new Note(Case, "x"), PageWorld.NewKey());
        var asked = await product.Dataverse.Requests.CountDuringAsync(async () =>
        {
            foreach (var name in (string[])["case.notes", "CASE.NOTE", "case.note%2f", "smp_case"])
                Assert.Equal("403 denied", (await RunAsync(product.Site, product.Url, new Note(Case, "x"), PageWorld.NewKey(), name)).Outcome);
        });
        Assert.Equal(0, asked);
    }
}
