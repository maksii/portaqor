using System.Diagnostics;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

namespace Portaqor.TestKit.Tests;

public sealed class HelperTests
{
    [Fact]
    public async Task Eventually_waits_and_then_explains()
    {
        var calls = 0;
        await Eventually.TrueAsync(() => ++calls == 3);
        await Eventually.PassesAsync(() => Assert.True(++calls > 5));
        var error = await Assert.ThrowsAnyAsync<XunitException>(() => Eventually.TrueAsync(() => false, TimeSpan.FromMilliseconds(50), "a miracle"));
        Assert.Contains("a miracle", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<XunitException>(() => Eventually.PassesAsync(() => Assert.Equal(1, 2), TimeSpan.FromMilliseconds(50)));
        await Assert.ThrowsAnyAsync<XunitException>(() => Eventually.StaysTrueAsync(() => false, TimeSpan.FromSeconds(1)));
        await Eventually.StaysTrueAsync(() => true, TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public void A_used_port_is_not_free()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        Assert.False(FreePort.IsFree(((System.Net.IPEndPoint)listener.LocalEndpoint).Port));
        Assert.True(FreePort.IsFree(FreePort.Next()));
    }
}
