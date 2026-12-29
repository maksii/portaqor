using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Hosting;

/// <summary>
/// Compares the settings of each portal with what a page needs to call this service. Their mistakes stop the page before it sends anything, so no log
/// of the service has them. Only on request, because the service itself does not know its public address.
/// </summary>
internal sealed class PortalCheck(SiteRegistry sites, SiteSettingReader settings)
{
    /// <summary>On unless somebody writes False.</summary>
    public const string GrantSetting = "Connector/ImplicitGrantFlowEnabled";

    /// <summary>Client IDs, separated by semicolons.</summary>
    public const string ClientSetting = "ImplicitGrantFlow/RegisteredClientId";

    /// <summary>A header that only reports has a setting of its own, and blocks nothing.</summary>
    public const string PolicySetting = "HTTP/Content-Security-Policy";

    /// <returns>What is wrong, and what could not be checked.</returns>
    public async Task<(IReadOnlyList<string> Faults, IReadOnlyList<string> Unchecked)> RunAsync(Uri publicUrl, CancellationToken cancellationToken)
    {
        // A slow site should not keep the others waiting. Keep within the initial Dataverse budget and report in site order.
        var readings = new (IReadOnlyList<SiteSetting> Found, ErrorCode? Error)[sites.Sites.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(sites.Sites.Index(), options, async (entry, token) =>
        {
            var (index, site) = entry;
            try
            {
                readings[index] = (await settings.ReadAsync(site, [GrantSetting, ClientSetting, PolicySetting], DataversePurpose.Pages, token), null);
            }
            catch (PortaqorException exception)
            {
                readings[index] = ([], exception.Code);
            }
        });

        var (faults, open) = (new List<string>(), new List<string>());
        foreach (var (index, site) in sites.Sites.Index())
        {
            var (found, error) = readings[index];
            if (error is not null)
            {
                open.Add($"{site.Name}: The settings of the portal were not checked. Dataverse did not give them to the application user for pages ({error}).");
                continue;
            }

            foreach (var (name, judge) in new (string, Func<string?, (string? Fault, string? Unclear)>)[]
            {
                (GrantSetting, Grant), (ClientSetting, value => (Client(site, value), null)), (PolicySetting, value => (Policy(site, publicUrl, value), null)),
            })
            {
                var (fault, unclear) = Value(found, name) switch
                {
                    (_, { } reason) => (null, reason),
                    var (value, _) => judge(value),
                };
                if (fault is not null) faults.Add($"{site.Name}: {fault}");
                if (unclear is not null) open.Add($"{site.Name}: The site setting {name} was not checked, because {unclear}");
            }
        }

        return (faults, open);
    }

    private static (string? Value, string? Unclear) Value(IReadOnlyList<SiteSetting> found, string name) =>
        found.Where(setting => name.Equals(setting.Name, StringComparison.OrdinalIgnoreCase)).ToList() switch
        {
            [] => (null, null),
            [{ IsActive: false }] => (null, "it is inactive. Activate or delete it."),
            [{ IsInline: false }] => (null, "its value comes from an environment variable."),
            [{ IsReadable: false }] => (null, "its content cannot be read."),
            [var only] => (only.Value?.Trim(), null),
            _ => (null, "it exists several times."),
        };

    private static (string? Fault, string? Unclear) Grant(string? value) =>
        string.IsNullOrEmpty(value) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? (null, null)
        : value.Equals("false", StringComparison.OrdinalIgnoreCase) ? ($"The site setting {GrantSetting} is False, so the portal gives no token to a page. Set it to True or delete it.", null)
        : (null, "its value is neither True nor False.");

    private static string? Client(SiteRuntime site, string? value)
    {
        var own = site.Settings.ClientId;
        var registered = (value ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (registered.Contains(own, StringComparer.Ordinal)) return null;
        return registered.FirstOrDefault(id => id.Equals(own, StringComparison.OrdinalIgnoreCase)) is { } other
            ? $"The site setting {ClientSetting} has the client ID '{other}', but the service expects '{own}'. Write it the same way in both, with the same capital letters, and in the page."
            : $"The site setting {ClientSetting} does not have the client ID '{own}', so the portal gives no token for it. Add it. Several IDs are separated by ';'.";
    }

    private static string? Policy(SiteRuntime site, Uri publicUrl, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        // An address that pages really call, because a source can also name a path.
        var target = new Uri(publicUrl, $"{publicUrl.AbsolutePath.TrimEnd('/')}/v1/{site.Name}/events");
        return site.Settings.Origins.Select(origin => ConnectPolicy.BlockedBy(value, new Uri(origin), target)).FirstOrDefault(blocked => blocked is not null) is { } directive
            ? $"The content security policy in the site setting {PolicySetting} blocks calls to {publicUrl.GetLeftPart(UriPartial.Path)}, because "
                + (directive is "connect-src" ? "connect-src does not allow it." : "it has no connect-src, and default-src does not allow it.")
                + $" Add {publicUrl.GetLeftPart(UriPartial.Authority)} to connect-src."
            : null;
    }
}
