using System.Diagnostics;
using System.Globalization;
using Npgsql;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class PostgresTests(PostgresFixture postgres, ITestOutputHelper output)
{
    private static async Task<object?> RunAsync(string connection, string sql)
    {
        await using var source = NpgsqlDataSource.Create(connection);
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    [Fact]
    public async Task The_shared_server_keeps_the_suite_on_a_disposable_volume()
    {
        var server = await postgres.ServerAsync();
        var storage = await server.RunAsync("sh", "-c", "stat -f -c %T \"$PGDATA\"");
        Assert.NotEqual("tmpfs", storage.Trim());
        Assert.Equal("off", await RunAsync(server.ConnectionString(), "show fsync"));
    }

    [Fact]
    public async Task Databases_are_quick_copies_of_one_template_and_separate()
    {
        await postgres.ServerAsync();
        var built = 0;
        async Task PrepareAsync(string connection)
        {
            Interlocked.Increment(ref built);
            await RunAsync(connection, "create table item as select n from generate_series(1, 1000) n");
        }

        var first = await postgres.CreateDatabaseAsync("sample", PrepareAsync);
        var watch = Stopwatch.StartNew();
        var second = await postgres.CreateDatabaseAsync("sample", PrepareAsync);
        output.WriteLine($"A copy took {watch.ElapsedMilliseconds} ms.");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"A copy took {watch.ElapsedMilliseconds} ms.");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => postgres.CreateDatabaseAsync("sample", PrepareAsync)));

        await RunAsync(first, "delete from item");
        Assert.Equal((0L, 1000L, 1), ((long)(await RunAsync(first, "select count(*) from item"))!, (long)(await RunAsync(second, "select count(*) from item"))!, built));
        Assert.StartsWith(PostgresServer.DefaultTag.Split('.', '-')[0], (string)(await RunAsync(second, "show server_version"))!, StringComparison.Ordinal);
        var server = await postgres.ServerAsync();
        Assert.StartsWith($"pq-{Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "tests"}-", server.Name, StringComparison.Ordinal);
        await server.DropDatabaseAsync(first);
        await Assert.ThrowsAsync<PostgresException>(() => RunAsync(first, "select 1"));
    }

    [Fact]
    public async Task An_own_server_survives_a_crash_and_can_be_paused()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        await using var server = await PostgresServer.StartAsync("crash", durable: true, "max_connections=20");
        // The port stays free while the server is down only when no connection can get it by chance.
        Assert.InRange(server.Port, 1024, 32767);
        var database = await server.CreateDatabaseAsync();
        Assert.Equal("20", await RunAsync(database, "show max_connections"));
        foreach (var setting in new[] { "fsync", "synchronous_commit", "full_page_writes" }) Assert.Equal("on", await RunAsync(database, $"show {setting}"));
        await RunAsync(database, "create table kept (n int); insert into kept values (7)");

        await server.KillAsync();
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => RunAsync(database + ";Timeout=3", "select 1"));
        await server.StartAgainAsync();
        Assert.Equal(7, await RunAsync(database, "select n from kept"));
        Assert.Contains("not properly shut down", await server.LogsAsync(), StringComparison.Ordinal);

        await server.PauseAsync();
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => RunAsync(database + ";Timeout=2;Command Timeout=2", "select 1"));
        await server.UnpauseAsync();
        await Eventually.PassesAsync(async () => Assert.Equal(7, await RunAsync(database, "select n from kept")));

        await using var open = new NpgsqlConnection(database + ";Application Name=victim;Pooling=false");
        await open.OpenAsync();
        Assert.Equal(1, await server.TerminateConnectionsAsync(application: "victim"));
        await using var command = new NpgsqlCommand("select 1", open);
        await Assert.ThrowsAnyAsync<NpgsqlException>(command.ExecuteScalarAsync);
        Assert.Contains("kept", await server.RunAsync("pg_dump", "-U", "postgres", new NpgsqlConnectionStringBuilder(database).Database!), StringComparison.Ordinal);
        Assert.Equal(PostgresServer.DefaultTag.Split('.', '-')[0], (await server.RunAsync("postgres", "--version")).Split(' ')[2][..2].ToString(CultureInfo.InvariantCulture));
    }
}
