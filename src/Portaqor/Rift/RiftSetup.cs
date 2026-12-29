using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>Registers the module Rift.</summary>
internal static class RiftSetup
{
    public static void Add(IServiceCollection services)
    {
        // Outgoing
        services.AddSingleton<OutboundTransport>(_ => new OutboundTransport());
        services.AddSingleton<ClientCertificates>();
        services.AddSingleton<OutboundFactory>();
        services.AddSingleton<IOutboundFactory>(services => services.GetRequiredService<OutboundFactory>());
        services.AddSingleton<IInstanceActivity, ServiceActivity>();
        services.AddSingleton<IDeliveryControl, DeliveryControl>();

        // Incoming
        services.AddSingleton<HookBodies>(_ => new HookBodies());
        services.AddSingleton<CallerTokens>();
        services.AddSingleton<CallerVerifier>();
        services.AddSingleton<EventStore>();
        services.AddSingleton<IEndpointModule, HookEndpoints>();
        services.AddSingleton<IStartupCheck, RiftCheck>();
        services.AddSingleton<IExpiryWatch, RiftExpiryWatch>();

        // Jobs of both directions
        services.AddSingleton<IWorkSource, HookWork>();
        services.AddSingleton<IWorkSource, CatchUpWork>();
        services.AddSingleton<IWorkSource, WebhookWork>();
    }
}
