using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Pipeline;

/// <summary>What must happen to a request before anything else sees it.</summary>
internal sealed class FirstMiddleware(PortaqorModel model) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        // Outside everything else, so that every answer passes it, whoever writes it. With problems the settings are missing and nothing is served.
        if (model.Problems.Count == 0) BoundAnswers(app);

        // The web server writes the query string into its span, and a host can switch off that it hides the values. Portaqor refuses such calls, but
        // the span would still have the token.
        app.Use((http, following) =>
        {
            http.Features.Get<IHttpActivityFeature>()?.Activity.SetTag("url.query", null);
            return following(http);
        });

        // With problems the service does not start, and the settings may be missing. Without a proxy the middleware would believe everybody.
        if (model.Problems.Count == 0 && model.Settings.Proxy is { HasProxy: true } proxy) app.UseForwardedHeaders(Options(proxy));
        next(app);
    };

    private static void BoundAnswers(IApplicationBuilder app)
    {
        var services = app.ApplicationServices;
        var (room, settings, time) = (services.GetRequiredService<AnswerRoom>(), services.GetRequiredService<PortaqorSettings>(), services.GetRequiredService<TimeProvider>());
        var logger = services.GetRequiredService<ILogger<AnswerBody>>();
        app.Use(async (http, following) =>
        {
            var inner = http.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
            using var body = new AnswerBody(http, inner, room, settings, time, logger);
            http.Features.Set<IHttpResponseBodyFeature>(body);
            http.Features.Set(body);
            try
            {
                await following(http);
                await body.EndAsync();
            }
            finally
            {
                http.Features.Set(inner);
            }
        });
    }

    private static ForwardedHeadersOptions Options(ProxySettings proxy)
    {
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = proxy.ForwardLimit };
        // The defaults trust the own machine, which nobody has configured.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var network in proxy.KnownNetworks) options.KnownIPNetworks.Add(network);
        foreach (var address in proxy.KnownProxies) options.KnownProxies.Add(address);
        return options;
    }
}

/// <summary>
/// Refuses a setting of ASP.NET Core that believes the forwarded headers of everybody. With it anyone could choose his own address, and no limit for
/// public calls would hold.
/// </summary>
internal sealed class ForwardedHeadersCheck(IConfiguration configuration) : IStartupCheck
{
    public int Order => 0;

    public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        if (string.Equals(configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
            report.Error("ASPNETCORE_FORWARDEDHEADERS_ENABLED is true. It believes the client address that anybody sends. Remove it, and name the proxies in Portaqor:Proxy.");
        return Task.CompletedTask;
    }
}
