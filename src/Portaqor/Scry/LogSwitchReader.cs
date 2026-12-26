using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <summary>Reads the switches at the start, when somebody changed them, and every 10 seconds in case that hint was lost.</summary>
internal sealed partial class LogSwitchReader(
    LogSwitches switches, IDatabase database, IChangeSignal signal, StartupState startup, TimeProvider time, ILogger<LogSwitchReader> logger) : BackgroundService
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        using var subscription = signal.Subscribe(Hints.Log, _ => _changed.Writer.TryWrite(true), () => _changed.Writer.TryWrite(true));
        while (true)
        {
            try
            {
                await switches.ReadAsync(database, stoppingToken);
            }
            catch (PortaqorException)
            {
                // The database is away. What is known goes on and ends by itself.
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(logger, exception.GetType().Name, (exception as PostgresException)?.SqlState ?? "-");
            }

            using var limit = new CancellationTokenSource(Longest, time);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, limit.Token);
            await ((Task)_changed.Reader.WaitToReadAsync(either.Token).AsTask()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            stoppingToken.ThrowIfCancellationRequested();
            _changed.Reader.TryRead(out _);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The switches for detailed logging could not be read: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string error, string? state);
}
