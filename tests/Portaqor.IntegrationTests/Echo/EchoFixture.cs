using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Two instances for all tests of a class. Each test uses its own contacts and keys.</summary>
public sealed class EchoFixture(PostgresFixture postgres) : IAsyncLifetime
{
    internal EchoWorld World { get; private set; } = null!;

    internal Product Second { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        World = await EchoWorld.StartAsync(postgres);
        Second = await World.AddInstanceAsync();
    }

    public ValueTask DisposeAsync() => World.DisposeAsync();
}
