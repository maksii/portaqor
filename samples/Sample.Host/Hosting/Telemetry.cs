using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Sample.Hosting;

/// <summary>
/// Portaqor writes traces and metrics with the standard .NET classes, under the name <c>Portaqor</c>. Where they go is the host's choice. This sends them,
/// with the logs, to the OpenTelemetry collector in <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>. The other <c>OTEL_</c> variables of the standard work too.
/// </summary>
public static class Telemetry
{
    public static WebApplicationBuilder AddSampleTelemetry(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"])) return builder;

        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource("Portaqor", "Microsoft.AspNetCore").AddProcessor(new NoAddresses()))
            .WithMetrics(metrics => metrics.AddMeter("Portaqor", "Microsoft.AspNetCore.Hosting", "System.Net.Http"))
            // Without the formatted text a log entry of Application Insights shows only its template, such as "{Source}: {Text}".
            // The scopes carry the reference, environment, site and originator of the call. Without them a handler's entry names none of them.
            .WithLogging(null, logging =>
            {
                logging.IncludeFormattedMessage = true;
                logging.IncludeScopes = true;
            })
            .UseOtlpExporter();
        return builder;
    }

    /// <summary>
    /// ASP.NET Core writes the full address of the caller into the span of a request. Portaqor shows a part of an address only, in its log, so the traces
    /// do without it: <c>client.address</c>, and <c>network.peer.address</c>, which is the caller where there is no proxy.
    /// </summary>
    private sealed class NoAddresses : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            data.SetTag("client.address", null);
            data.SetTag("network.peer.address", null);
        }
    }
}
