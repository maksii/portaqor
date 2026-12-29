using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Azure;

/// <summary>
/// The first step of the upgrade job in Azure, rehearsed against PostgreSQL: the administrator there is not a superuser, but may make roles. The script
/// makes the role of the service, and <c>upgrade --service-role</c> gives it its rights.
/// </summary>
public sealed class ServiceRoleScriptTests(PostgresFixture postgres)
{
    private static readonly string Script = File.ReadAllText(Repository.PathOf("deploy", "azure", "service-role.sh"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_upgrade_job_makes_a_role_that_can_run_the_service_and_sets_a_new_password()
    {
        var server = await postgres.ServerAsync();
        var database = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()).Database!;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (owner, service) = ($"pq_owner_{suffix}", $"Pq_Service_{suffix}");
        var ownerPassword = Guid.NewGuid().ToString("N");
        await server.CreateLoginAsync(owner, ownerPassword);
        await server.RunAsync("psql", "-U", "postgres", "-v", "ON_ERROR_STOP=1",
            "-c", $"ALTER ROLE {owner} CREATEROLE",
            "-c", $"ALTER DATABASE {database} OWNER TO {owner}",
            // Everything that the job sends is written into the log of the server.
            "-c", $"ALTER ROLE {owner} SET log_statement = 'all'");

        // Capital letters in the name, and signs in the password, that a careless quoting would break.
        var First = $"invented {suffix} pass'word \"1\"; $x \\y";
        await RunScriptAsync(First);
        await RunScriptAsync(First);

        using var upgrade = new TestDatabase(ConnectionString(owner, ownerPassword));
        var report = new List<string>();
        await new Migrator(upgrade.Database, TimeProvider.System).RunAsync(Migration.All, service, report.Add, Token);
        Assert.Contains($"{service} has the rights of the service.", report);
        Assert.DoesNotContain(report, line => line.Contains("could NOT be set", StringComparison.Ordinal));

        await using (var connection = await OpenAsync(First))
        {
            Assert.Empty(await ServiceRole.FindMissingAsync(connection, Token));
            await using var owns = new NpgsqlCommand("SELECT count(*) FROM pg_class WHERE relowner = (SELECT oid FROM pg_roles WHERE rolname = current_user)", connection);
            Assert.Equal(0L, await owns.ExecuteScalarAsync(Token));
        }

        await RunScriptAsync("invented-second-password");
        await using (await OpenAsync("invented-second-password"))
        {
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(async () => await (await OpenAsync(First)).DisposeAsync());
        Assert.Equal(PostgresErrorCodes.InvalidPassword, refused.SqlState);

        // The job sent the statements of the password, and neither password is in the log of the server.
        var log = await server.LogsAsync();
        Assert.Contains($"ALTER USER \"{service}\" PASSWORD 'SCRAM-SHA-256", log, StringComparison.Ordinal);
        Assert.False(log.Contains(ownerPassword, StringComparison.Ordinal), "The PostgreSQL log contains the owner password.");
        Assert.DoesNotContain($"invented {suffix}", log, StringComparison.Ordinal);
        Assert.DoesNotContain("invented-second-password", log, StringComparison.Ordinal);

        // As the job runs it: everything comes from the environment.
        Task<string> RunScriptAsync(string password) => server.RunWithEnvironmentAsync(new Dictionary<string, string>
        {
            ["PGHOST"] = "127.0.0.1", ["PGDATABASE"] = database, ["PGUSER"] = owner, ["PGPASSWORD"] = ownerPassword,
            ["SERVICE_ROLE"] = service, ["SERVICE_PASSWORD"] = password,
        }, "sh", "-c", Script);

        // As infrastructure.bicep writes it: the password quoted, and its quotes doubled.
        async Task<NpgsqlConnection> OpenAsync(string password)
        {
            var connection = new NpgsqlConnection(
                $"Host=127.0.0.1;Port={server.Port};Database={database};Username={service};Password=\"{password.Replace("\"", "\"\"", StringComparison.Ordinal)}\";Pooling=false");
            await connection.OpenAsync(Token);
            return connection;
        }

        string ConnectionString(string user, string password) => new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = server.Port, Database = database, Username = user, Password = password,
        }.ConnectionString;
    }
}
