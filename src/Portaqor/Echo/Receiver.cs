using System.Net;
using System.Net.Sockets;
using Portaqor.Calls;
using Portaqor.Configuration;

namespace Portaqor.Echo;

/// <summary>
/// One contact or visitor on one site with all streams on this instance. Its rules are asked once for all of them. The members change only under
/// the lock of <see cref="LiveStreams"/>.
/// </summary>
internal sealed class Receiver(SiteRuntime site, Originator originator, byte[]? visitorKeyHash)
{
    public SiteRuntime Site { get; } = site;

    public Originator Originator { get; } = originator;

    public byte[]? VisitorKeyHash { get; } = visitorKeyHash;

    public List<LiveStream> Streams { get; } = new(1);

    /// <summary>When the next check begins.</summary>
    public long CheckAt { get; set; }

    public bool IsChecking { get; set; }

    /// <summary>Beginning of the last check that has ended. The permissions known from it count for a limited time.</summary>
    public long AnsweredAt { get; set; }
}

/// <summary>Whom a limit for visitors counts.</summary>
internal static class VisitorAddress
{
    /// <summary>A user of IPv6 has 2^64 addresses, so the network counts. Without an address everybody shares one entry.</summary>
    public static IPAddress Of(CallState call)
    {
        if (call.ClientAddress is not { } address) return IPAddress.None;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily is not AddressFamily.InterNetworkV6) return address;
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }
}
