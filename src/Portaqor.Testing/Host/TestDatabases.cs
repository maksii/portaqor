using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Testing;

/// <summary>
/// Databases with the newest schema. One server for each source and process, because its start takes longer than most tests. By default each database is a copy
/// of a template, which is quicker than running all migrations again.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "It lives as long as the process.")]
internal sealed class TestDatabases
{
    private const string Variable = "PORTAQOR_TESTING_POSTGRES";
    private static readonly Dictionary<string, TestDatabases> All = [];

    private readonly SemaphoreSlim _turn = new(1);
    private readonly string? _source;
    private readonly string _prefix = $"portaqor_test_{Guid.NewGuid():N}";
    private string? _server;
    private int _count;
    private bool _hasTemplate;

    private TestDatabases(string? source) => _source = source;

    public static TestDatabases For(string? source)
    {
        source ??= Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(source)) source = null;
        lock (All) return All.TryGetValue(source ?? "", out var found) ? found : All[source ?? ""] = new TestDatabases(source);
    }

    /// <summary>Creates a database and returns its connection string.</summary>
    public async Task<string> CreateAsync(bool useTemplate, CancellationToken cancellationToken)
    {
        string name;
        await _turn.WaitAsync(cancellationToken);
        try
        {
            var isGiven = _source?.Contains('=', StringComparison.Ordinal) == true;
            _server ??= isGiven ? _source! : (await TemporaryPostgres.StartAsync(_source, $"You can also set {Variable} to a connection string.", cancellationToken)).ConnectionString;
            name = $"{_prefix}_{++_count}";
            if (useTemplate)
            {
                if (!_hasTemplate)
                {
                    await CreateAndMigrateAsync(_prefix, cancellationToken);
                    if (isGiven) AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(_server);
                    _hasTemplate = true;
                }

                await RunAsync(_server, $"CREATE DATABASE {name} TEMPLATE {_prefix}", cancellationToken);
                return Named(_server, name);
            }
        }
        finally
        {
            _turn.Release();
        }

        // Migrations on private databases can run in parallel.
        return await CreateAndMigrateAsync(name, cancellationToken);
    }

    public Task DropAsync(string connection)
    {
        using (var pooled = new NpgsqlConnection(connection)) NpgsqlConnection.ClearPool(pooled);
        return RunAsync(_server!, $"DROP DATABASE IF EXISTS {new NpgsqlConnectionStringBuilder(connection).Database} WITH (FORCE)", CancellationToken.None);
    }

    private async Task<string> CreateAndMigrateAsync(string name, CancellationToken cancellationToken)
    {
        var connection = Named(_server!, name);
        await RunAsync(_server!, $"CREATE DATABASE {name}", cancellationToken);
        try
        {
            var unpooled = new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("ConnectionStrings:Portaqor", unpooled), new("Portaqor:Dataverse:Url", "https://dataverse.example.com")]).Build();
            using (var database = new PostgresDatabase(SettingsLoader.Load(configuration, []), NullLogger<PostgresDatabase>.Instance))
                await new Migrator(database, TimeProvider.System).RunAsync(Migration.All, null, _ => { }, cancellationToken);
            // Nobody may be connected to a database that is copied, whatever the product pools.
            if (name == _prefix) await RunAsync(_server!, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_prefix}'", cancellationToken);
            return connection;
        }
        catch
        {
            await DropAsync(connection);
            throw;
        }
    }

    private void Remove(string server)
    {
        try
        {
            RunAsync(server, $"DROP DATABASE IF EXISTS {_prefix} WITH (FORCE)", CancellationToken.None).Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The server went before this process. Nobody could do anything about it here.
        }
    }

    private static string Named(string server, string database) => new NpgsqlConnectionStringBuilder(server) { Database = database }.ConnectionString;

    private static async Task RunAsync(string connection, string sql, CancellationToken cancellationToken)
    {
        await using var opened = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString);
        await opened.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, opened);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
