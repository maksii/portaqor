using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>The product's database class for one connection string, with a configuration that a test can change while it runs.</summary>
internal sealed class TestDatabase : IDisposable
{
    private readonly IConfigurationRoot _configuration;

    public TestDatabase(string connection, params (string Key, string Value)[] settings)
    {
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("ConnectionStrings:Portaqor", connection),
            new("Portaqor:Dataverse:Url", "https://dataverse.example.com"),
            .. settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value)),
        ]).Build();
        Settings = SettingsLoader.Load(_configuration, []);
        Database = new PostgresDatabase(Settings, NullLogger<PostgresDatabase>.Instance);
    }

    public PortaqorSettings Settings { get; }

    public PostgresDatabase Database { get; }

    /// <summary>As when a mounted file with settings changes.</summary>
    public void Change(string key, string value)
    {
        _configuration[key] = value;
        _configuration.Reload();
    }

    public async Task<object?> ScalarAsync(string sql, params NpgsqlParameter[] parameters)
    {
        await using var command = Database.Source.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) is { } value and not DBNull ? value : null;
    }

    public async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters) => await ScalarAsync(sql, parameters);

    public void Dispose() => Database.Dispose();
}
