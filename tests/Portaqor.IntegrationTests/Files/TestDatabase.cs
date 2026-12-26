using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>A new database with the schema, for code that needs a database and not the whole module Storage.</summary>
internal sealed class TestDatabase : IDatabase, IChangeSignal, IAsyncDisposable
{
    private TestDatabase(string connectionString)
    {
        ConnectionString = connectionString;
        Source = NpgsqlDataSource.Create(connectionString);
        Unprepared = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = 10 }.ConnectionString);
        Units = new WorkUnits(this, this, NullLogger<UnitOfWork>.Instance);
    }

    public string ConnectionString { get; }

    public NpgsqlDataSource Source { get; }

    public NpgsqlDataSource Unprepared { get; }

    public WorkUnits Units { get; }

    public bool IsAvailable => true;

    public ConcurrentQueue<string> Hints { get; } = new();

    public static async Task<TestDatabase> CreateAsync(PostgresFixture postgres) => new(await Schema.CreateDatabaseAsync(postgres));

    public static async Task<TestDatabase> CreateAsync(PostgresServer server) => new(await Schema.CreateDatabaseAsync(server));

    /// <summary>The same database through another address, for example one that can be cut.</summary>
    public TestDatabase Through(int port) => new(new NpgsqlConnectionStringBuilder(ConnectionString) { Port = port, Timeout = 5 }.ConnectionString);

    public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Source.OpenConnectionAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL cannot be reached.", exception);
        }
    }

    public async Task<int> ExecuteAsync(string sql, params object[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var command = Command(sql, values);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) is T value ? value : default;
    }

    public void Ring(string hint) => Hints.Enqueue(hint);

    public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null) => throw new NotSupportedException();

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        await Unprepared.DisposeAsync();
    }

    private NpgsqlCommand Command(string sql, object[] values)
    {
        var command = Source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}

/// <summary>Hides one word, so a test sees what went through it.</summary>
internal sealed class TestRedactor : IRedactor
{
    public string Redact(string text) => text.Replace("hunter2", "***", StringComparison.Ordinal).Replace('\0', '\uFFFD');

    public string Describe(Exception exception) => Redact($"{exception.GetType().Name}: {exception.Message}");
}
