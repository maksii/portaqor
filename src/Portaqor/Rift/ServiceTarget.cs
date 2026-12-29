using System.Collections.Frozen;

namespace Portaqor.Rift;

/// <summary>
/// Keeps the requests of a service at its registered address. A path can contain input of a page, and <c>//evil/x</c> or
/// <c>../admin</c> would take the credential of the service to another place.
/// </summary>
/// <param name="service">Registered name.</param>
/// <param name="registered">The registered address, which ends with a slash.</param>
/// <param name="questions">What <see cref="Question"/> made of the paths that only ask.</param>
/// <param name="changes">What <see cref="Change"/> made of the paths where every request changes something.</param>
internal sealed class ServiceTarget(string service, Uri registered, FrozenSet<string>? questions = null, FrozenSet<string>? changes = null)
{
    private readonly string _prefix = registered.AbsolutePath;

    public void Check(HttpRequestMessage request)
    {
        // The message has no address: it can be the input of somebody who tries to break out.
        if (request.RequestUri is not { IsAbsoluteUri: true } address || request.Headers.Host is not null || !IsInside(address))
            throw new PortaqorException(ErrorCode.Failed, $"A request to the service '{service}' leaves its registered address. Use relative addresses without '..' and '//'.");
    }

    /// <summary>
    /// A POST that the host has registered as a question. The text must be the same, in the form that goes over the wire: a path that only means the
    /// same to some servers, for example with another case or an escaped letter, counts as a change.
    /// </summary>
    public bool Asks(HttpRequestMessage request) =>
        questions is not null && request.Method == HttpMethod.Post && request.RequestUri is { IsAbsoluteUri: true } address && questions.Contains(address.PathAndQuery);

    /// <summary>
    /// Path and query of a registered question from the root of the server, or null when no request can have this form. An address that .NET would write
    /// in another way is refused, because it would never match.
    /// </summary>
    public static string? Question(Uri registered, string? path) =>
        !string.IsNullOrWhiteSpace(path) && path[0] is not '?' && Uri.TryCreate(registered.AbsoluteUri + path, UriKind.Absolute, out var address)
        && address.PathAndQuery == registered.AbsolutePath + path && new ServiceTarget("", registered).IsInside(address)
            ? address.PathAndQuery : null;

    /// <summary>
    /// The host has said that this request changes something, whatever its method is. A path that some server may take for a registered one counts too:
    /// the mistake would be to send a change twice.
    /// </summary>
    public bool Changes(HttpRequestMessage request) =>
        ServiceRequests.IsMarked(request) || (changes is { Count: > 0 } && request.RequestUri is { IsAbsoluteUri: true } address && changes.Contains(Change(address.AbsolutePath)));

    /// <summary>The decoded path without trailing slashes. The set compares it without regard to case.</summary>
    public static string Change(string path)
    {
        // Use the same two decoding rounds as IsInside, in case a proxy decodes once before forwarding.
        if (!path.Contains('%', StringComparison.Ordinal)) return path.TrimEnd('/');
        var decoded = Uri.UnescapeDataString(path);
        if (decoded.Contains('%', StringComparison.Ordinal)) decoded = Uri.UnescapeDataString(decoded);
        return decoded.TrimEnd('/');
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
            if (!path.Contains('%', StringComparison.Ordinal)) return true;
            path = Uri.UnescapeDataString(path);
        }

        return IsPlain(path) && Uri.UnescapeDataString(path) == path;
    }

    private static bool IsPlain(string path) =>
        !path.Contains("..", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal) && !path.Contains('\\', StringComparison.Ordinal);
}
