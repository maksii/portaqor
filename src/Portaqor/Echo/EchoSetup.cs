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
        services.AddSingleton<IInstanceActivity, LiveActivity>();
        services.AddSingleton<TopicQuestions>();
        services.AddSingleton<EventsEndpoint>();
        services.AddSingleton<IEndpointModule>(provider => provider.GetRequiredService<EventsEndpoint>());
        services.AddSingleton<IEndpointModule, NotificationsEndpoint>();
        services.AddSingleton<IEndpointModule, PresenceEndpoint>();
        services.AddSingleton<IEndpointModule, ConversationEndpoint>();
        services.AddSingleton<IRetentionTask, ConversationSweep>();
        services.AddSingleton<IRetentionTask, ConversationChanges>();
        services.AddSingleton<NotificationStore>();
        services.AddSingleton<IRetentionTask>(services => services.GetRequiredService<NotificationStore>());
        services.AddSingleton<IRetentionTask, EventRetention>();
        services.AddSingleton<IRetentionTask, StateSweep>();
        services.AddSingleton<PresenceSweep>();
        services.AddSingleton<IRetentionTask>(services => services.GetRequiredService<PresenceSweep>());
        services.AddHostedService<EventReader>();
        services.AddHostedService<StreamWatch>();
        services.AddHostedService<PresenceWriter>();
    }
}
