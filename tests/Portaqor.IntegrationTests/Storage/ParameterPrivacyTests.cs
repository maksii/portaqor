using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Echo;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class ParameterPrivacyTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Policy = "Portaqor:Database:RequirePrivateLogs";

    [Fact]
    public async Task Private_logs_are_checked_on_new_connections_including_after_rotation()
    {
        var safe = await Schema.CreateDatabaseAsync(postgres);
        var unsafeDatabase = await Schema.CreateDatabaseAsync(postgres);
        using var owner = new TestDatabase(safe);
        var name = new NpgsqlConnectionStringBuilder(safe).Database;
        await owner.ExecuteAsync($"ALTER DATABASE {name} SET log_parameter_max_length = 0");
        var other = new NpgsqlConnectionStringBuilder(unsafeDatabase).Database;
        await owner.ExecuteAsync($"ALTER DATABASE {other} SET log_statement = 'all'");
        await owner.ExecuteAsync($"ALTER DATABASE {other} SET log_parameter_max_length = -1");
        using var test = new TestDatabase(safe, (Policy, "true"));
        var report = new StartupReport();
        await new DatabaseCheck(test.Database).CheckAsync(report, Token);
        Assert.Empty(report.Errors);
        test.Change("ConnectionStrings:Portaqor", unsafeDatabase);
        var refused = new StartupReport();
        await new DatabaseCheck(test.Database).CheckAsync(refused, Token);
        Assert.Contains("log_parameter_max_length", Assert.Single(refused.Errors), StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => { using var denied = test.Database.Source.OpenConnection(); });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await test.Database.Unprepared.OpenConnectionAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Database.OpenDirectAsync("check", 0, Token));
        test.Change("ConnectionStrings:Portaqor", safe);
        await owner.ExecuteAsync($"ALTER DATABASE {name} SET log_parameter_max_length_on_error = 50");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await test.Database.OpenAsync(Token));
    }

    [Fact]
    public async Task With_statement_logging_on_conversation_and_other_values_stay_out_of_server_logs()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        await using var server = await PostgresServer.StartAsync("privacy", durable: false,
            "log_parameter_max_length=0", "log_parameter_max_length_on_error=0", "log_statement=all", "log_min_duration_statement=0");
        var database = await Schema.CreateDatabaseAsync(server);
        // Prove the search sees both forms when parameter logging is allowed in one isolated test connection.
        var control = $"control-{Guid.NewGuid():N}";
        await using (var probe = new NpgsqlConnection(database + ";Pooling=false"))
        {
            await probe.OpenAsync(Token);
            await using var enable = new NpgsqlCommand("SET log_parameter_max_length = -1", probe);
            await enable.ExecuteNonQueryAsync(Token);
            await using var query = new NpgsqlCommand("SELECT $1::text, $2::bytea", probe);
            query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = control });
            query.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = Encoding.UTF8.GetBytes(control) });
            await query.ExecuteScalarAsync(Token);
        }

        await using var world = await EchoWorld.StartAsync(postgres, new() { [Policy] = "true" }, oneSite: true, database: database,
            register: p => p.Scope("order").WithoutRecord("test").Allow(Rule.SignedIn()).Conversations<Comment>(2, TimeSpan.FromMinutes(1)));
        var (ada, ben) = (Guid.NewGuid(), Guid.NewGuid());
        object[] keys = [new { name = "order", key = "a" }];
        await using var first = await world.OpenAsync(ada, keys);
        await using var second = await world.OpenAsync(ben, keys);
        await Task.WhenAll(first.UntilAsync("ready"), second.UntilAsync("ready"));
        using var writer = world.Client(ada);
        using var reader = world.Client(ben);
        var room = (await RequestAsync(writer, "open")).GetProperty("id").GetGuid();
        await RequestAsync(reader, "open");
        var text = $"message-{Guid.NewGuid():N}";
        var sent = await RequestAsync(writer, "send", room, new { text });
        Assert.Contains(text, sent.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(text, (await RequestAsync(reader, "read")).GetRawText(), StringComparison.Ordinal);
        await RequestAsync(reader, "mark", room, through: 1);

        // A text field and a binary value in an ordinary query exercise both server representations.
        var value = $"field-{Guid.NewGuid():N}";
        Assert.Equal(value, await world.ScalarAsync("SELECT $1::text WHERE octet_length($2::bytea) > 0 /* parameters-checked */", new NpgsqlParameter<string> { TypedValue = value }, new NpgsqlParameter<byte[]> { TypedValue = Encoding.UTF8.GetBytes(value) }));
        await Eventually.TrueAsync(async () => (await server.LogsAsync()).Contains("parameters-checked", StringComparison.Ordinal));
        var logs = await server.LogsAsync();
        Assert.Contains(control, logs, StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes(control)), logs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSERT INTO portaqor.conversation", logs, StringComparison.OrdinalIgnoreCase);
        foreach (var marker in new[] { text, value })
        {
            Assert.DoesNotContain(marker, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(Encoding.UTF8.GetBytes(marker)), logs, StringComparison.OrdinalIgnoreCase);
        }

        static async Task<JsonElement> RequestAsync(HttpClient client, string action, Guid? id = null, object? data = null, int? through = null)
        {
            Guid? request = action == "send" ? Guid.NewGuid() : null;
            using var answer = await client.PostAsJsonAsync("/v1/customers/conversation", new { scope = "order", key = "a", action, id, request, data, through }, Token);
            answer.EnsureSuccessStatusCode();
            return await answer.Content.ReadFromJsonAsync<JsonElement>(Token);
        }
    }
}
