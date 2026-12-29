using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;
using Portaqor.Hosting;

namespace Portaqor;

/// <summary>Adds Portaqor to an ASP.NET Core host.</summary>
public static class PortaqorHostExtensions
{
    /// <summary>
    /// Registers Portaqor. Settings come from the <c>Portaqor</c> configuration section. The temporary file store and the
    /// file scanner are replaced with normal service registrations of <see cref="ITemporaryFileStore"/> and
    /// <see cref="IFileScanner"/>.
    /// </summary>
    /// <remarks>
    /// Mistakes in registrations and configuration are all reported together, when the application starts or runs a command.
    /// </remarks>
    public static WebApplicationBuilder AddPortaqor(this WebApplicationBuilder builder, Action<PortaqorBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (builder.Services.Any(service => service.ServiceType == typeof(PortaqorBuilder)))
            throw new InvalidOperationException("AddPortaqor was called before. Register everything in one call, for example with modules.");
        var registered = new PortaqorBuilder(builder.Services);
        configure(registered);
        HostingSetup.Add(builder.Services, registered);
        return builder;
    }

    /// <summary>
    /// Adds the optional SignalR transport to <see cref="MapPortaqor"/>. For Azure, pass the service origin
    /// and chain <c>AddAzureSignalR</c> from the Azure SDK. The ordinary event stream and polling remain available.
    /// </summary>
    public static ISignalRServerBuilder AddPortaqorSignalR(this IServiceCollection services, Uri? azureEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return SignalREndpoint.Add(services, azureEndpoint);
    }

    /// <summary>Maps the HTTP API, the incoming calls, the health checks and, when added, the staff page.</summary>
    public static IEndpointRouteBuilder MapPortaqor(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        HealthEndpoints.Map(endpoints);
        var model = endpoints.ServiceProvider.GetRequiredService<PortaqorModel>();
        // With problems nothing starts. They are reported there, all together.
        if (model.Problems.Count > 0 || !model.Settings.Workers.Api) return endpoints;
        foreach (var module in endpoints.ServiceProvider.GetServices<IEndpointModule>()) module.Map(endpoints);
        return endpoints;
    }

    /// <summary>
    /// Runs the command in <paramref name="args"/> and returns the process exit code. Without a command it checks the
    /// configuration and serves until shutdown. Commands: <c>upgrade</c>, <c>check</c>, <c>contract</c>,
    /// <c>contact export|erase</c>, <c>work list|release|discard</c>, <c>log detail</c>.
    /// </summary>
    public static async Task<int> RunPortaqorAsync(this WebApplication app, string[] args)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            var command = CommandLine.Parse(args);
            // Before the configuration is required: the wrong settings can be incomplete, and that would hide the reason.
            if (command is not null && CommandLine.Refusal(command.Value.Arguments) is { } refusal)
            {
                await Console.Error.WriteLineAsync(refusal);
                return CommandLine.UsageError;
            }

            // The browser contract uses no runtime service. Resolving all commands would require their credentials.
            var contract = command?.Name == "contract";
            if (!contract) app.Services.GetRequiredService<PortaqorModel>().Require();
            if (command is not var (name, arguments))
            {
                await app.RunAsync();
                return 0;
            }

            using var stop = new CancellationTokenSource();
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
            await using (app)
            {
                IEnumerable<IPortaqorCommand> commands = contract
                    ? [app.Services.GetRequiredService<ContractCommand>()]
                    : app.Services.GetServices<IPortaqorCommand>();
                return await CommandLine.RunAsync(commands, name, arguments, Console.Out, Console.Error, stop.Token);
            }

            void Stop(PosixSignalContext context)
            {
                context.Cancel = true;
                stop.Cancel();
            }
        }
        catch (PortaqorStartupException exception)
        {
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
    }
}
