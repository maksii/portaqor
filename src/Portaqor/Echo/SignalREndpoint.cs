using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Hosting;
using Portaqor.Pipeline;

namespace Portaqor.Echo;

/// <summary>The browser uses a direct WebSocket in both deployments. Only the host negotiates with Azure.</summary>
internal sealed class SignalREndpoint : IEndpointModule
{
    public const string Path = "/v1/signalr";

    public static ISignalRServerBuilder Add(IServiceCollection services, Uri? azureEndpoint)
    {
        if (azureEndpoint is not null)
        {
            if (!azureEndpoint.IsAbsoluteUri || azureEndpoint.Scheme != Uri.UriSchemeHttps || azureEndpoint.AbsolutePath != "/"
                || azureEndpoint.UserInfo.Length != 0 || azureEndpoint.Query.Length != 0 || azureEndpoint.Fragment.Length != 0)
                throw new ArgumentException("Give the HTTPS origin of the Azure SignalR service.", nameof(azureEndpoint));
            services.AddSingleton(_ => new SignalRRelay(azureEndpoint));
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEndpointModule, SignalREndpoint>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, OriginCheck>());
        return services.AddSignalR().AddHubOptions<EventsHub>(options =>
        {
            // A 64 KiB events request as a JSON string, plus headers. The regular byte limits still apply after decoding.
            options.MaximumReceiveMessageSize = 160 * 1024;
            options.EnableDetailedErrors = false;
            options.DisableImplicitFromServicesParameters = true;
        });
    }

    public void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapHub<EventsHub>(Path, options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.ApplicationMaxBufferSize = 192 * 1024;
        });

    /// <summary>
    /// WebSockets do not enforce CORS. Check the browser before the upgrade. Follow checks its actual site again.
    /// Keep the SDK's negotiation response inside the process, away from the browser and its address bar.
    /// </summary>
    private sealed class OriginCheck(PortaqorModel model, SignalRRelay? relay = null) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            if (model.Problems.Count == 0 && model.Settings.Workers.Api)
                app.UseWhen(http => IsHub(http.Request.Path), branch =>
                {
                    if (relay is not null) branch.UseWebSockets();
                    branch.Use(CheckAsync);
                });
            next(app);
        };

        private static bool IsHub(PathString path) =>
            path == Path || path == Path + "/" || path.StartsWithSegments(Path + "/negotiate") || path.StartsWithSegments(Path + "/refresh");

        private Task CheckAsync(HttpContext http, RequestDelegate next)
        {
            var request = http.Request;
            PageHeaders.Protect(http.Response.Headers);
            if (request.Path != Path && request.Path != Path + "/" || request.QueryString.HasValue)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return Task.CompletedTask;
            }

            if (!model.Sites.Sites.Any(site => PageHeaders.AllowsOrigin(request, site, out _)))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            return relay is null ? next(http) : relay.ConnectAsync(http, next);
        }
    }
}
