using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Sigil;

/// <summary>Reads the pinned keys before the service accepts calls. A file that is wrong or missing stops the start.</summary>
internal sealed class PortalKeyCheck(PortalKeys keys, SiteRegistry sites, Notices notices) : IStartupCheck
{
    public int Order => 20;

    public async Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        await keys.LoadAsync(report, cancellationToken);
        // Also for the command "check", which does not start the watch.
        foreach (var site in sites.Sites) notices.Set(PortalKeys.Source(site), keys.Warnings(site), site.Environment, site);
    }
}
