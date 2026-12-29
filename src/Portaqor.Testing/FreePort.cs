using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Portaqor.Testing;

/// <summary>Free TCP ports of this machine.</summary>
internal static class FreePort
{
    // Below the ports that Windows (from 49152) and Linux (from 32768) give to outgoing connections. A server that a test stops for a while
    // would otherwise lose its port to any connection of another program.
    private const int First = 20000, End = 32000;
    private static readonly ConcurrentDictionary<int, bool> Given = new();

    /// <summary>A port that was free a moment ago and that this process has not given out before. No outgoing connection takes it, but another server can.</summary>
    public static int Next()
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var port = Random.Shared.Next(First, End);
            if (IsFree(port) && Given.TryAdd(port, true)) return port;
        }
        throw new InvalidOperationException($"No free port between {First} and {End}.");
    }

    /// <summary>Whether nothing listens on a port of the loopback address.</summary>
    public static bool IsFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
