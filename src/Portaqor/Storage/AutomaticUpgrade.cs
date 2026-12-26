using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>
/// <c>Portaqor:Database:AutoUpgrade</c>, which only the environment Development accepts: upgrades before the startup checks look at the schema.
/// </summary>
internal sealed partial class AutomaticUpgrade(PortaqorSettings settings, Migrator migrator, TimeProvider time, ILogger<AutomaticUpgrade> logger) : IHostedLifecycleService
{
    // In a development environment PostgreSQL often starts together with the service.
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(1);

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!settings.Database.AutoUpgrade) return;
        var start = time.GetTimestamp();
        while (true)
        {
            try
            {
                await migrator.RunAsync(Migration.All, null, line => LogLine(logger, line), cancellationToken);
                return;
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable && time.GetElapsedTime(start) < Longest)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
            }
            catch (PortaqorException exception)
            {
                throw new PortaqorStartupException([exception.Message]);
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Upgrade: {Line}")]
    private static partial void LogLine(ILogger logger, string line);
}
