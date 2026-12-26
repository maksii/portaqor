using System.Net;
using System.Net.Sockets;

namespace Portaqor.Rift;

/// <summary>Which addresses an outgoing call may reach.</summary>
internal static class AddressFilter
{
    /// <summary>Addresses that give away credentials of the host, and addresses of nobody. Also refused when they are listed.</summary>
    private static readonly IPNetwork[] Never = Networks(
        "0.0.0.0/8", "169.254.0.0/16", "168.63.129.16/32", "100.100.100.200/32", "192.0.0.192/32", "224.0.0.0/4", "240.0.0.0/4",
        "::/128", "fe80::/10", "ff00::/8", "fd00:ec2::254/128", "fd20:ce::254/128");

    /// <summary>Private and special networks. Refused unless they are listed.</summary>
    private static readonly IPNetwork[] Special = Networks(
        "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.31.196.0/24", "192.52.193.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "192.175.48.0/24", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
        "2001::/23", "2001:db8::/32", "2002::/16", "2620:4f:8000::/48", "3fff::/20");

    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

    /// <remarks><c>onlyListed</c>: For plain HTTP, which is possible only inside a listed network.</remarks>
    public static bool IsAllowed(IPAddress address, IReadOnlyList<IPNetwork> listed, bool onlyListed = false)
    {
        foreach (var part in Unwrap(address))
        {
            if (Contains(Never, part)) return false;
            if (Contains(listed, part)) continue;
            if (onlyListed || Contains(Special, part)) return false;
            if (part.AddressFamily is AddressFamily.InterNetworkV6 && !GlobalV6.Contains(part) && !Nat64.Contains(part)) return false;
        }

        return true;
    }

    /// <summary>The address without its scope, and every IPv4 address inside it: mapped, NAT64, 6to4 and ISATAP.</summary>
    private static IEnumerable<IPAddress> Unwrap(IPAddress address)
    {
        if (address.AddressFamily is AddressFamily.InterNetwork)
        {
            yield return address;
            yield break;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            yield return address.MapToIPv4();
            yield break;
        }

        var bytes = address.GetAddressBytes();
        var plain = new IPAddress(bytes);
        yield return plain;
        if (Nat64.Contains(plain)) yield return new IPAddress(bytes.AsSpan(12, 4));
        if (bytes[0] == 0x20 && bytes[1] == 0x02) yield return new IPAddress(bytes.AsSpan(2, 4));
        if ((bytes[8] & 0xFC) == 0 && bytes[9] == 0 && bytes[10] == 0x5E && bytes[11] == 0xFE) yield return new IPAddress(bytes.AsSpan(12, 4));
    }

    private static bool Contains(IReadOnlyList<IPNetwork> networks, IPAddress address)
    {
        foreach (var network in networks)
        {
            if (network.Contains(address)) return true;
        }

        return false;
    }

    private static IPNetwork[] Networks(params string[] networks) => [.. networks.Select(IPNetwork.Parse)];
}
