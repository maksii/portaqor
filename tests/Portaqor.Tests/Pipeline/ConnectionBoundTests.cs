using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.Tests.Pipeline;

public sealed class ConnectionBoundTests
{
    [Theory]
    [InlineData(16L << 20, 1024)]
    [InlineData(384L << 20, 4096)]
    [InlineData(768L << 20, 8192)]
    public void The_most_connections_follow_from_the_memory(long memory, long most) => Assert.Equal(most, ConnectionBound.For(memory));

    [Theory]
    [InlineData(4096, 2048, 1536)]
    [InlineData(8192, 4096, 3072)]
    public void Half_is_kept_to_refuse_and_a_quarter_of_the_rest_for_calls(long bound, long served, long streams) =>
        Assert.Equal((served, streams), (ConnectionBound.Served(bound), ConnectionBound.StreamRoom(bound)));

    [Fact]
    public void The_web_server_has_the_bound_unless_the_host_has_set_one()
    {
        var usual = ConnectionBound.For(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        Assert.Equal(usual, Configured(null, null));
        Assert.Equal(7, Configured(options => options.Limits.MaxConcurrentConnections = 7, null));
        Assert.Equal(7, Configured(null, options => options.Limits.MaxConcurrentConnections = 7));

        static long? Configured(Action<KestrelServerOptions>? before, Action<KestrelServerOptions>? after)
        {
            var services = new ServiceCollection();
            if (before is not null) services.Configure(before);
            PipelineSetup.Add(services);
            if (after is not null) services.Configure(after);
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxConcurrentConnections;
        }
    }
}
