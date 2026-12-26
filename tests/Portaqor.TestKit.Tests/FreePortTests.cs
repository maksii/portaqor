using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class FreePortTests
{
    [Fact]
    public void A_port_is_free_new_and_not_one_that_an_outgoing_connection_gets()
    {
        var ports = Enumerable.Range(0, 200).Select(_ => FreePort.Next()).ToList();

        Assert.Equal(200, ports.Distinct().Count());
        Assert.All(ports, port => Assert.InRange(port, 1024, 32767));
        using var listener = new TcpListener(IPAddress.Loopback, ports[0]);
        listener.Start();
        Assert.False(FreePort.IsFree(ports[0]));
    }
}
