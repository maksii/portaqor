using Microsoft.Extensions.DependencyInjection;

namespace Portaqor.Vestige;

/// <summary>Registers the module Vestige.</summary>
internal static class VestigeSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<IAuditTrail, AuditTrail>();
    }
}
