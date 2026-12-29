using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Pipeline;

/// <summary>Registers the module Pipeline.</summary>
internal static class PipelineSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<SharedCounters>();
        services.AddSingleton<PublicCalls>();
        services.AddSingleton<IPortalIdentityVerifier, PortalIdentityVerifier>();
        services.AddSingleton<IPageEdge, PageEdge>();
        services.AddSingleton<IRequestKeys, RequestKeys>();
        services.AddSingleton(provider => new AnswerRoom(AnswerRoom.ForThisProcess, provider.GetRequiredService<PortaqorSettings>().Limits.PublicCapacityPercent));
        services.AddSingleton<PageServices>();
        services.AddSingleton<UnknownNames>();
        services.AddSingleton<IEndpointModule, PageRoutes>();
        services.AddSingleton<IStartupFilter, FirstMiddleware>();
        services.AddSingleton<IStartupCheck, ForwardedHeadersCheck>();
        services.Configure<KestrelServerOptions>(options => options.AddServerHeader = false);
        // Before every other setting of the web server, also one that the host made before it added Portaqor.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<KestrelServerOptions>, ConnectionBoundSetup>());
        services.AddSingleton<IStartupCheck, StreamRoomCheck>();
        // Its entry "Request starting" has the query string. Portaqor refuses a token there, and nobody may find it in the log afterwards.
        services.Configure<LoggerFilterOptions>(options => options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning, null)));
    }
}
