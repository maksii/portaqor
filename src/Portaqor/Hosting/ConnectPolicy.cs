namespace Portaqor.Hosting;

/// <summary>
/// Decides like a browser whether the content security policy of a page lets it call an address: with <c>connect-src</c>, or with
/// <c>default-src</c> when there is none. See https://www.w3.org/TR/CSP3/#match-url-to-source-expression.
/// </summary>
internal static class ConnectPolicy
{
    private static readonly char[] Space = [' ', '\t', '\n', '\f', '\r'];

    /// <param name="header">The value of the header. It can hold several policies, and each of them must allow the call.</param>
    /// <param name="page">Where the page comes from. Only scheme, host and port count.</param>
    /// <param name="target">What it calls.</param>
    /// <returns>The directive that blocks the call, or null when nothing does.</returns>
    public static string? BlockedBy(string header, Uri page, Uri target)
    {
        foreach (var policy in header.Split(','))
        {
            // Of a directive that comes twice, browsers take the first one.
            var directives = policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(directive => directive.Split(Space, StringSplitOptions.RemoveEmptyEntries))
                .DistinctBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(parts => parts[0], parts => parts[1..], StringComparer.OrdinalIgnoreCase);
            var name = Array.Find(["connect-src", "default-src"], directives.ContainsKey);
            if (name is not null && !Array.Exists(directives[name], source => Matches(source, page, target))) return name;
        }

        return null;
    }

    private static bool Matches(string source, Uri page, Uri target)
    {
        if (source is "*") return target.Scheme is "https" or "http" || target.Scheme == page.Scheme;
        if (source.Equals("'self'", StringComparison.OrdinalIgnoreCase))
            return page.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase) && SchemeFits(page.Scheme, target.Scheme) && PortFits(page.Port, page.IsDefaultPort, target);
        // 'none', nonces, hashes and keywords for scripts.
        if (source.StartsWith('\'')) return false;

        var rest = source;
        var scheme = page.Scheme;
        if (source.IndexOf("://", StringComparison.Ordinal) is > 0 and var end) (scheme, rest) = (source[..end], source[(end + 3)..]);
        else if (source.EndsWith(':')) return SchemeFits(source[..^1], target.Scheme);
        if (!SchemeFits(scheme, target.Scheme)) return false;

        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var (server, path) = slash < 0 ? (rest, "") : (rest[..slash], rest[slash..]);
        // An address of IPv6 has colons of its own.
        var colon = server.LastIndexOf(':');
        var (host, port) = colon < 0 || server.EndsWith(']') ? (server, null) : (server[..colon], server[(colon + 1)..]);
        return HostFits(host, target.Host) && PortFits(port, target) && PathFits(path, target.AbsolutePath);
    }

    /// <summary>A source for HTTP also allows HTTPS, but not the other way round.</summary>
    private static bool SchemeFits(string source, string target) =>
        source.Equals(target, StringComparison.OrdinalIgnoreCase) || (source.Equals("http", StringComparison.OrdinalIgnoreCase) && target == "https");

    /// <summary><c>*.example.com</c> is every host below <c>example.com</c>, but not that one itself.</summary>
    private static bool HostFits(string source, string host) =>
        source is "*" || (source.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(source[1..], StringComparison.OrdinalIgnoreCase)
            : source.Equals(host, StringComparison.OrdinalIgnoreCase));

    private static bool PortFits(string? source, Uri target) => source switch
    {
        null => target.IsDefaultPort,
        "*" => true,
        _ => int.TryParse(source, out var port) && PortFits(port, port is 80, target),
    };

    private static bool PortFits(int source, bool isDefault, Uri target) =>
        source == target.Port || (isDefault && source is 80 && target is { Port: 443, Scheme: "https" });

    /// <summary>A path with a slash at the end is a folder. Any other one is exactly this address.</summary>
    private static bool PathFits(string source, string path)
    {
        if (source is "" or "/") return true;
        // CSP compares decoded segments. A literal %2F inside a segment is never a directory separator.
        var (wanted, asked) = (source.Split('/'), path.Split('/'));
        var folder = source.EndsWith('/');
        if (wanted.Length > asked.Length || (!folder && wanted.Length != asked.Length)) return false;
        for (var index = 0; index < wanted.Length - (folder ? 1 : 0); index++)
        {
            if (Uri.UnescapeDataString(wanted[index]) != Uri.UnescapeDataString(asked[index])) return false;
        }

        return true;
    }
}
