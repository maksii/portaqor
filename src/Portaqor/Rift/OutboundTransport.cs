using System.Net;
using System.Net.Sockets;

namespace Portaqor.Rift;

/// <summary>Makes the connections of all outgoing calls: services, their token addresses and receivers of webhooks. Singleton.</summary>
/// <remarks><c>resolve</c>: Finds the addresses of a host. Tests replace it.</remarks>
internal sealed class OutboundTransport(Func<string, CancellationToken, Task<IPAddress[]>> resolve)
{
    public OutboundTransport() : this(Dns.GetHostAddressesAsync) { }

    /// <summary>For addresses from the configuration, with the check of what they resolve to.</summary>
    /// <remarks><c>listed</c>: Private networks that the operator allows.</remarks>
    public SocketsHttpHandler Create(IReadOnlyList<IPNetwork> listed)
    {
        var handler = CreateUnchecked();
        handler.ConnectCallback = (context, cancellationToken) => ConnectAsync(context, listed, cancellationToken);
        return handler;
    }

    /// <summary>
    /// For addresses that the operator or the platform sets and that are often private: the issuer of a calling system, and the managed identity of
    /// the host. The other rules are the same.
    /// </summary>
    public static SocketsHttpHandler CreateUnchecked() => new()
    {
        // A redirect or a proxy would take the credential to an address that nobody has checked.
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        // The limit for the size counts what arrives, so nothing may grow afterwards.
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, IReadOnlyList<IPNetwork> listed, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var plain = context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps;
        var addresses = await resolve(host, cancellationToken);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        foreach (var address in addresses)
        {
            if (!AddressFilter.IsAllowed(address, listed, plain)) throw new AddressRefusedException(host, address, plain);
        }

        // Exactly the checked addresses. A second lookup could answer something else.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>A host has an address that outgoing calls must not reach. Nothing was sent.</summary>
internal sealed class AddressRefusedException(string host, IPAddress address, bool plain) : Exception(
    plain ? $"{host} has the address {address}. Plain http is possible only inside AllowedNetworks."
        : $"{host} has the address {address}, which is private or special and not in AllowedNetworks.");
