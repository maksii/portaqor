using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>
/// Listens for the hints of all instances on one connection of its own. While it has none, everybody still finds the news by asking the
/// database now and then.
/// </summary>
internal sealed partial class ChangeListener(
    PostgresDatabase database, ChangeSignal signal, StartupState startup, TimeProvider time, ILogger<ChangeListener> logger) : BackgroundService
{
    // PostgreSQL does not say goodbye when the network breaks. Without a question from here the listener would wait forever.
    private const int KeepAliveSeconds = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        var failures = 0;
        while (true)
        {
            try
            {
                await ListenAsync(() => failures = 0, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                if (failures++ == 0) LogLost(logger, exception is PortaqorException ? exception.Message : exception.GetType().Name);
            }
            finally
            {
                signal.SetConnected(false);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(failures > 1 ? 1000 : 100), time, stoppingToken);
        }
    }

    private async Task ListenAsync(Action connected, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenDirectAsync("listener", KeepAliveSeconds, cancellationToken);
        connection.Notification += (_, notification) => signal.Receive(notification.Payload, notification.PID);
        await using (var listen = new NpgsqlCommand($"LISTEN {ChangeSignal.Channel}", connection)) await listen.ExecuteNonQueryAsync(cancellationToken);
        connected();
        signal.SetConnected(true);
        LogListening(logger);
        while (true) await connection.WaitAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening for changes of other instances.")]
    private static partial void LogListening(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection for changes of other instances is lost: {Problem} Until it is back, changes are found by asking.")]
    private static partial void LogLost(ILogger logger, string problem);
}
