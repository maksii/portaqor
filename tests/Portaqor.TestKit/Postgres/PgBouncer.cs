using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;

namespace Portaqor.TestKit;

/// <summary>
/// PgBouncer in transaction mode before a <see cref="PostgresServer"/>, as a connection pooler in front of the database is. Every database of the server
/// is reached through it under its own name.
/// </summary>
public sealed class PgBouncer : IAsyncDisposable
{
    // The digest of the image that was tried. A newer one is taken by changing this line.
    private const string Image = "edoburu/pgbouncer@sha256:60da975e9d47dd4785df5f855ee803dd54a185cc9509a6c81497b18756cabc08";
    private const int ListenPort = 5432;
    private readonly IContainer _container;

    private PgBouncer(IContainer container) => _container = container;

    /// <summary>Starts the pooler.</summary>
    /// <param name="server">The server behind it.</param>
    /// <param name="name">Part of the container name, which becomes <c>pq-{name}-…</c>.</param>
    /// <param name="connectionsPerDatabase">Connections of the pooler to the server for each database and user. Small, so that clients share them.</param>
    public static async Task<PgBouncer> StartAsync(PostgresServer server, string name = "tests", int connectionsPerDatabase = 8)
    {
        var admin = new NpgsqlConnectionStringBuilder(server.ConnectionString());
        var container = new ContainerBuilder(Image)
            .WithName($"pq-{name}-pgbouncer-{Guid.NewGuid():N}"[..Math.Min(48, name.Length + 24)])
            .WithEnvironment("DB_HOST", server.Address)
            .WithEnvironment("DATABASE_URL", $"postgres://{admin.Username}:{admin.Password}@{server.Address}:5432/")
            .WithEnvironment("AUTH_TYPE", "scram-sha-256")
            .WithEnvironment("POOL_MODE", "transaction")
            .WithEnvironment("DEFAULT_POOL_SIZE", connectionsPerDatabase.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .WithEnvironment("MAX_CLIENT_CONN", "500")
            // Every transaction goes to the next server connection, so nothing that stays on a session can work by chance.
            .WithEnvironment("SERVER_ROUND_ROBIN", "1")
            .WithEnvironment("LISTEN_PORT", ListenPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .WithPortBinding(ListenPort, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("process up"))
            .Build();
        await container.StartAsync();
        return new PgBouncer(container);
    }

    /// <summary>The same connection string, but through the pooler.</summary>
    public string Through(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        Host = _container.Hostname == "localhost" ? "127.0.0.1" : _container.Hostname, Port = _container.GetMappedPublicPort(ListenPort),
    }.ConnectionString;

    /// <summary>The address that the server sees for connections of the pooler.</summary>
    public string Address => _container.IpAddress;

    /// <summary>Everything the pooler logged.</summary>
    public async Task<string> LogsAsync()
    {
        var (output, errors) = await _container.GetLogsAsync();
        return output + errors;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
