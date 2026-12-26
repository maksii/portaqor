namespace Portaqor.Rift;

/// <summary>
/// Keeps the requests of a service at its registered address. A path can contain input of a page, and <c>//evil/x</c> or
/// <c>../admin</c> would take the credential of the service to another place.
/// </summary>
internal sealed class ServiceTarget(string service, Uri registered)
{
    private readonly string _prefix = registered.AbsolutePath;

    public void Check(HttpRequestMessage request)
    {
        // The message has no address: it can be the input of somebody who tries to break out.
        if (request.RequestUri is not { IsAbsoluteUri: true } address || request.Headers.Host is not null || !IsInside(address))
            throw new PortaqorException(ErrorCode.Failed, $"A request to the service '{service}' leaves its registered address. Use relative addresses without '..' and '//'.");
    }

    private bool IsInside(Uri address)
    {
        if (address.Scheme != registered.Scheme || address.Port != registered.Port || !string.Equals(address.IdnHost, registered.IdnHost, StringComparison.OrdinalIgnoreCase)
            || address.UserInfo.Length > 0 || address.Fragment.Length > 0)
            return false;
        var path = address.AbsolutePath;
        if (!path.StartsWith(_prefix, StringComparison.Ordinal)) return false;
        // The server behind a proxy can decode once more than the proxy.
        for (var round = 0; round < 2; round++)
        {
            if (!IsPlain(path)) return false;
            path = Uri.UnescapeDataString(path);
        }

        return IsPlain(path) && Uri.UnescapeDataString(path) == path;
    }

    private static bool IsPlain(string path) =>
        !path.Contains("..", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal) && !path.Contains('\\', StringComparison.Ordinal);
}
