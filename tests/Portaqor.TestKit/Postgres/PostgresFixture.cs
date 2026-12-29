using Xunit;

namespace Portaqor.TestKit;

/// <summary>
/// The PostgreSQL server that all tests of an assembly share. It starts with the first database that is asked for, and the test is skipped when Docker
/// does not run.
/// <para>Register it once: <c>[assembly: AssemblyFixture(typeof(PostgresFixture))]</c>, and take it as a constructor parameter.</para>
/// </summary>
public class PostgresFixture : IAsyncLifetime
{
    private readonly Lazy<Task<PostgresServer?>> _server;

    /// <summary>Creates the fixture. Nothing starts yet.</summary>
    public PostgresFixture() => _server = new(async () => await PostgresServer.IsDockerAvailableAsync() ? await PostgresServer.StartSharedAsync(Name) : null);

    /// <summary>
    /// Part of the container name. A test project can override it, and whoever shares a machine sets <c>PORTAQOR_TESTS_NAME</c>, so that everybody
    /// knows his own containers.
    /// </summary>
    protected virtual string Name => Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") is { Length: > 0 } name ? name : "tests";

    /// <summary>The server. Skips the test when Docker does not run.</summary>
    public async Task<PostgresServer> ServerAsync()
    {
        var server = await _server.Value;
        if (server is null) Requirement.Missing("Docker does not run, so there is no PostgreSQL.");
        return server;
    }

    /// <summary>A new database for one test class or one test. See <see cref="PostgresServer.CreateDatabaseAsync"/>.</summary>
    public async Task<string> CreateDatabaseAsync(string? template = null, Func<string, Task>? prepare = null) =>
        await (await ServerAsync()).CreateDatabaseAsync(template, prepare);

    /// <inheritdoc />
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_server.IsValueCreated && !_server.Value.IsFaulted && await _server.Value is { } server) await server.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
