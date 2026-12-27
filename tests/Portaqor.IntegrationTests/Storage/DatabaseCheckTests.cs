using Npgsql;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Storage;

public sealed class DatabaseCheckTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_newest_schema_is_accepted()
    {
        using var test = await CreateAsync();

        var report = await CheckAsync(test);

        Assert.Empty(report.Errors);
        Assert.Empty(report.WaitingFor);
        // The test server does not write safely.
        Assert.Equal("PostgreSQL synchronous_commit is off. A crash can lose recent changes and cause completed jobs to run again.", Assert.Single(report.Warnings));
    }

    [Fact]
    public async Task A_failed_schema_query_returns_the_connection_to_the_pool()
    {
        var connection = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { MaxPoolSize = 1, Timeout = 1 };
        using var test = new TestDatabase(connection.ConnectionString);
        await test.ExecuteAsync("CREATE SCHEMA portaqor; CREATE TABLE portaqor.schema_version (version integer)");
        await Assert.ThrowsAsync<PostgresException>(() => SchemaVersion.OpenCheckedAsync(test.Database, Token));

        Assert.Equal(1, await test.ScalarAsync("SELECT 1"));
    }

    [Fact]
    public async Task An_empty_or_old_database_is_refused_and_not_changed()
    {
        using var empty = new TestDatabase(await postgres.CreateDatabaseAsync());
        Assert.Equal(["The database has no schema for Portaqor. Run the command: upgrade"], (await CheckAsync(empty)).Errors);
        Assert.Equal(false, await empty.ScalarAsync("SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'portaqor')"));

        using var old = await CreateAsync();
        await old.ExecuteAsync("DELETE FROM portaqor.schema_version WHERE version = (SELECT max(version) FROM portaqor.schema_version)");
        Assert.Equal(
            [$"The database has version {Migration.Newest - 1}, and this service needs {Migration.Newest}. Run the command: upgrade"], (await CheckAsync(old)).Errors);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1000, false)]
    public async Task A_newer_database_decides_whether_this_service_may_use_it(int compatibleFrom, bool isAccepted)
    {
        using var test = await CreateAsync();
        await test.ExecuteAsync($"INSERT INTO portaqor.schema_version (version, name, checksum, compatible_from, applied_by) VALUES (1000, 'x', '', {compatibleFrom}, 'x')");

        var report = await CheckAsync(test);

        if (isAccepted) Assert.Empty(report.Errors);
        else Assert.EndsWith("is too old.", Assert.Single(report.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_rights_are_named_with_the_command_that_gives_them()
    {
        using var admin = await CreateAsync();
        var role = $"role_{Guid.NewGuid():N}";
        await admin.ExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD 'test-password'");
        using var service = new TestDatabase(new NpgsqlConnectionStringBuilder(admin.Settings.Database.Connection.Value) { Username = role, Password = "test-password" }.ConnectionString);

        Assert.EndsWith("Run the command: upgrade --service-role NAME", Assert.Single((await CheckAsync(service)).Errors), StringComparison.Ordinal);

        await new Migrator(admin.Database, TimeProvider.System).RunAsync(Migration.All, role, _ => { }, Token);
        Assert.Empty((await CheckAsync(service)).Errors);

        await admin.ExecuteAsync($"REVOKE DELETE, UPDATE ON portaqor.job FROM {role}");
        Assert.Equal(
            [$"The role {role} lacks rights on 1 tables, first portaqor.job (DELETE, UPDATE). Run the command: upgrade --service-role {role}"], (await CheckAsync(service)).Errors);
    }

    [Fact]
    public async Task The_upgrade_of_a_database_that_does_not_exist_says_so()
    {
        var right = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync());
        using var missing = new TestDatabase(new NpgsqlConnectionStringBuilder(right.ConnectionString) { Database = "missing" }.ConnectionString);

        var refused = await Assert.ThrowsAsync<PortaqorException>(() => new Migrator(missing.Database, TimeProvider.System).RunAsync(Migration.All, null, _ => { }, Token));

        Assert.Equal("The database does not exist. Create it on the PostgreSQL server first, with CREATE DATABASE.", refused.Message);
    }

    [Fact]
    public async Task A_wrong_password_or_database_is_a_mistake_and_an_outage_is_not()
    {
        var right = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 2 };
        using var password = new TestDatabase(new NpgsqlConnectionStringBuilder(right.ConnectionString) { Password = "wrong-password" }.ConnectionString);
        using var database = new TestDatabase(new NpgsqlConnectionStringBuilder(right.ConnectionString) { Database = "missing" }.ConnectionString);
        using var text = new TestDatabase("Host=x;Pasword=wrong-password");
        using var server = new TestDatabase(new NpgsqlConnectionStringBuilder(right.ConnectionString) { Port = FreePort.Next() }.ConnectionString);

        Assert.Contains("28P01", Assert.Single((await CheckAsync(password)).Errors), StringComparison.Ordinal);
        Assert.Contains("3D000", Assert.Single((await CheckAsync(database)).Errors), StringComparison.Ordinal);
        Assert.Equal(["ConnectionStrings:Portaqor is not a connection string for PostgreSQL."], (await CheckAsync(text)).Errors);
        // StartupService waits for this one.
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => CheckAsync(server))).Code);
    }

    [Fact]
    public async Task Values_in_the_log_of_the_server_are_a_warning()
    {
        using var test = await CreateAsync();
        var name = new NpgsqlConnectionStringBuilder(test.Settings.Database.Connection.Value).Database;

        await test.ExecuteAsync($"ALTER DATABASE {name} SET log_min_duration_statement = 1000");
        test.Database.Source.Clear();
        Assert.Contains((await CheckAsync(test)).Warnings, warning => warning.Contains("log_parameter_max_length = 0", StringComparison.Ordinal));

        await test.ExecuteAsync($"ALTER DATABASE {name} SET log_parameter_max_length = 0");
        test.Database.Source.Clear();
        Assert.DoesNotContain((await CheckAsync(test)).Warnings, warning => warning.Contains("log_parameter_max_length = 0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Notifications_that_do_not_arrive_are_a_warning()
    {
        // The direct connection leads to another database, so what is sent through the pool never arrives, as behind a pooler.
        using var test = new TestDatabase(await Schema.CreateDatabaseAsync(postgres), ("Portaqor:Database:DirectConnectionString", await postgres.CreateDatabaseAsync()));

        var report = await CheckAsync(test);

        Assert.Empty(report.Errors);
        Assert.Contains(report.Warnings, warning => warning.Contains("Portaqor:Database:DirectConnectionString", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgreSQL_15_stops_the_start_and_the_upgrade()
    {
        var direct = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync());
        await using var proxy = new CutConnection(direct.Port) { ChangeAnswers = ClaimVersion15 };
        using var test = new TestDatabase(new NpgsqlConnectionStringBuilder(direct.ConnectionString) { Port = proxy.Port }.ConnectionString);

        Assert.Equal(["PostgreSQL 15 is too old. Portaqor needs 16 or later."], (await CheckAsync(test)).Errors);
        var exception = await Assert.ThrowsAsync<PortaqorException>(() => new Migrator(test.Database, TimeProvider.System).RunAsync(Migration.All, null, _ => { }, Token));
        Assert.Equal("PostgreSQL 15 is too old. Portaqor needs 16 or later.", exception.Message);

        static void ClaimVersion15(Span<byte> answer)
        {
            var name = "server_version\0"u8;
            if (answer.IndexOf(name) is >= 0 and var at) "15"u8.CopyTo(answer[(at + name.Length)..]);
        }
    }

    private static async Task<StartupReport> CheckAsync(TestDatabase test)
    {
        var report = new StartupReport();
        await new DatabaseCheck(test.Database).CheckAsync(report, Token);
        return report;
    }

    private async Task<TestDatabase> CreateAsync() => new(await Schema.CreateDatabaseAsync(postgres));
}
