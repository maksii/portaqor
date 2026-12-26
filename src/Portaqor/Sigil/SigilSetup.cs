using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;

namespace Portaqor.Sigil;

/// <summary>Registers the module Sigil.</summary>
internal static class SigilSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<PortalKeys>();
        services.AddSingleton<IPortalTokenVerifier, PortalTokenVerifier>();
        services.AddHostedService<PortalKeyWatch>();
        services.AddSingleton<IStartupCheck, PortalKeyCheck>();
    }
}
