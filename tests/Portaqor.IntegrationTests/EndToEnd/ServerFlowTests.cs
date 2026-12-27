using System.Net;
using System.Text;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>The flows of the service desk on other servers than the usual one: behind a connection pooler, and on the oldest and on a too old PostgreSQL.</summary>
public sealed class ServerFlowTests(PostgresFixture postgres)
{
    private const string SlowNotifications = "The PostgreSQL notification check failed.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Name => Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") is { Length: > 0 } name ? name : "tests";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Everything_works_behind_PgBouncer_in_transaction_mode(bool hasDirectConnection)
    {
        // A server of its own, so that everybody who connects to it belongs to this test.
        await RequireDockerAsync();
        await using var server = await PostgresServer.StartAsync(Name);
        await using var pooler = await PgBouncer.StartAsync(server, Name);
        var direct = await Schema.CreateDatabaseAsync(server);
        var pooled = pooler.Through(direct);
        var settings = new Dictionary<string, string?> { ["Test:Database"] = direct };
        if (hasDirectConnection) settings["Portaqor:Database:DirectConnectionString"] = direct;

        await using var world = await DeskWorld.StartAsync(postgres, new DeskOptions { Database = pooled, Settings = settings });
        var second = await world.AddInstanceAsync();
        Assert.Equal(!hasDirectConnection, world.First.Logs.ToString().Contains(SlowNotifications, StringComparison.Ordinal));

        await RunEverythingAsync(world, second);

        var database = new NpgsqlConnectionStringBuilder(direct).Database!;
        var seenFromServer = await ConnectionsAsync(server, database);
        // Every query went through the pooler, and only the connections that must not were direct.
        Assert.Contains(seenFromServer, seen => seen.Address == pooler.Address && seen.Application.StartsWith("Portaqor", StringComparison.Ordinal));
        Assert.Equal(hasDirectConnection ? 2 : 0, seenFromServer.Count(seen => seen.Address != pooler.Address && seen.Application == "Portaqor listener"));
        Assert.DoesNotContain("ERROR", await pooler.LogsAsync(), StringComparison.Ordinal);
        // A statement that one connection prepared and another one got, which a pooler in this mode must not cause.
        Assert.DoesNotContain("prepared statement", await server.LogsAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Everything_works_on_PostgreSQL_16()
    {
        await RequireDockerAsync();
        await using var server = await PostgresServer.StartVersionAsync("16-alpine", Name);
        var database = await Schema.CreateDatabaseAsync(server);

        await using var world = await DeskWorld.StartAsync(postgres, new DeskOptions { Database = database });
        var second = await world.AddInstanceAsync();

        Assert.Equal(16, int.Parse(await ScalarAsync(database, "SELECT current_setting('server_version_num')"), System.Globalization.CultureInfo.InvariantCulture) / 10000);
        await RunEverythingAsync(world, second);
    }

    [Fact]
    public async Task A_real_PostgreSQL_15_stops_the_start_and_the_upgrade()
    {
        await RequireDockerAsync();
        await using var server = await PostgresServer.StartVersionAsync("15-alpine", Name);
        var database = server.ConnectionString();

        using var test = new TestDatabase(database);
        var refused = await Assert.ThrowsAsync<PortaqorException>(
            () => new Portaqor.Storage.Migrator(test.Database, TimeProvider.System).RunAsync(Portaqor.Storage.Migration.All, null, _ => { }, Token));
        Assert.Equal("PostgreSQL 15 is too old. Portaqor needs 16 or later.", refused.Message);
        Assert.Equal("0", await ScalarAsync(database, "SELECT count(*) FROM pg_namespace WHERE nspname = 'portaqor'"));

        var start = await Assert.ThrowsAnyAsync<Exception>(() => Product.StartAsync(postgres, _ => { }, new ProductOptions { Database = database }));
        Assert.Contains("PostgreSQL 15 is too old. Portaqor needs 16 or later.", start.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_real_standby_keeps_the_service_alive_and_not_ready_until_it_is_promoted()
    {
        await RequireDockerAsync();
        // Data on disk, because the server is stopped and started again with a standby.signal, which makes it a standby.
        await using var server = await PostgresServer.StartAsync(Name, durable: true);
        var database = await Schema.CreateDatabaseAsync(server);
        await server.RunAsync("sh", "-c", "touch \"$PGDATA/standby.signal\"");
        await server.StopAsync();
        await server.StartAgainAsync();
        Assert.Equal("True", await ScalarAsync(database, "SELECT pg_is_in_recovery()"));

        await using var product = await Product.StartAsync(postgres, _ => { }, new ProductOptions { Database = database });
        using var client = product.Client();
        async Task<System.Net.HttpStatusCode> StatusAsync(string path)
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Token);
            return response.StatusCode;
        }

        Assert.Equal(System.Net.HttpStatusCode.OK, await StatusAsync("/health/live"));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, await StatusAsync("/health/ready"));
        await Eventually.TrueAsync(() => product.Logs.Entries.Any(entry => entry.Contains("PostgreSQL is a standby", StringComparison.Ordinal)), what: "the reason in the log");

        // After the failover the same instance goes on, without a restart.
        Assert.Equal("True", await ScalarAsync(database, "SELECT pg_promote()"));
        await Eventually.TrueAsync(async () => await StatusAsync("/health/ready") == System.Net.HttpStatusCode.OK, TimeSpan.FromSeconds(60), "ready after the promotion");
    }

    private static async Task RequireDockerAsync()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
    }

    /// <summary>A save that tells other systems, a page that hears of it on another instance, a job with a file and an approval, and a signed call.</summary>
    private static async Task RunEverythingAsync(DeskWorld world, Product second)
    {
        await using var page = await world.OpenAsync(Ada, cases: [OfAda], on: second);
        var version = (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Json.GetProperty("@version").GetString();
        var change = new { caseId = OfAda, title = "Pump runs again", description = "", version };
        var saved = await world.RunAsync(Ada, "case.update", change, key: "pooler-request-0001");
        Assert.True(saved.Status == 200, saved.Text);
        // Enough of the same statements on both instances at once that the client library prepares them, over ever other server connections.
        var reads = await Task.WhenAll(Enumerable.Range(0, 60).Select(number => world.RunAsync(Ada, "case.read", new { id = OfAda }, on: number % 2 == 0 ? second : null)));
        Assert.All(reads, read => Assert.True(read.Status == 200, read.Text));
        // The stored answer, not a conflict with its own result.
        Assert.Equal(200, (await world.RunAsync(Ada, "case.update", change, key: "pooler-request-0001", on: second)).Status);
        await page.ShowsAsync($$"""changed {"scope":"case","key":"{{OfAda}}"}""");
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count == 1, TimeSpan.FromSeconds(20), "the webhook");

        var file = ("orders.csv", Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(1, 25).Select(number => $"SO-{5000 + number};{number}.50"))));
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: file);
        await using var progress = await world.OpenAsync(Ada, jobs: [job], on: second);
        await world.WaitForJobAsync(Ada, job, "waiting", second);
        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } }, on: second);
        Assert.True(approved.Status is 200 or 202 or 204, approved.Text);
        await progress.UntilAsync(() => progress.Events.Any(received => received.Event == "job" && received.Text("state") == "succeeded"), "the end of the import");
        Assert.Equal(25, world.Dataverse.Rows("smp_order").Count(row => ((string)row["smp_number"]!).StartsWith("SO-5", StringComparison.Ordinal)));

        const string Body = """{"number":"SO-1001","on":"2026-12-01T08:00:00Z"}""";
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(second.Url, "/v1/hooks/erp/order.shipped")) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        foreach (var (header, value) in new[] { ("webhook-id", "pooler-2"), ("webhook-timestamp", time), ("webhook-signature", Sign("pooler-2", time, Body)) }) request.Headers.Add(header, value);
        using var response = await http.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await Eventually.PassesAsync(async () => Assert.Equal((long)OrderStatus.Shipped, Convert.ToInt64(world.Dataverse.Find("smp_order", FirstOrder)!["smp_status"], System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static async Task<string> ScalarAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database + ";Pooling=false");
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        return $"{await command.ExecuteScalarAsync(Token)}";
    }

    private static async Task<List<(string Address, string Application)>> ConnectionsAsync(PostgresServer server, string database)
    {
        await using var connection = new NpgsqlConnection(server.ConnectionString() + ";Pooling=false");
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(host(client_addr), ''), application_name FROM pg_stat_activity WHERE datname = $1 AND backend_type = 'client backend'", connection)
        { Parameters = { new NpgsqlParameter<string> { TypedValue = database } } };
        await using var reader = await command.ExecuteReaderAsync(Token);
        var found = new List<(string, string)>();
        while (await reader.ReadAsync(Token)) found.Add((reader.GetString(0), reader.GetString(1)));
        return found;
    }
}
