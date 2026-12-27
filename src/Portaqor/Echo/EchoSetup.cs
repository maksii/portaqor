using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>Registers the module Echo.</summary>
internal static class EchoSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<IEventPublisher, EventPublisher>();
        services.AddSingleton<ILiveFactory, LiveFactory>();
        services.AddSingleton<EventStore>();
        services.AddSingleton<LiveStreams>();
        services.AddSingleton<TopicQuestions>();
        services.AddSingleton<IEndpointModule, EventsEndpoint>();
        services.AddSingleton<IRetentionTask, EventRetention>();
        services.AddSingleton<IRetentionTask, StateSweep>();
        services.AddHostedService<EventReader>();
        services.AddHostedService<StreamWatch>();
        services.AddHostedService<PresenceWriter>();
    }
}
