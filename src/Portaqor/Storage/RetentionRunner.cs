using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>Runs the retention tasks of all modules, each by itself, so a slow one does not hold up the others.</summary>
internal sealed partial class RetentionRunner(
    IEnumerable<IRetentionTask> tasks, IDatabase database, StartupState startup, TimeProvider time, ILogger<RetentionRunner> logger) : BackgroundService
{
    /// <summary>Between two batches, for everybody else who needs the disk.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan LongestStart = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.WaitUntilReadyAsync(stoppingToken);
        await Task.WhenAll(tasks.Select(task => RepeatAsync(task, stoppingToken)));
    }

    private async Task RepeatAsync(IRetentionTask task, CancellationToken cancellationToken)
    {
        // A service that restarts often must also reach the tasks that run every hour.
        var next = task.Every < LongestStart ? task.Every : LongestStart;
        while (true)
        {
            // Instances that started together do not stay together.
            var delay = task is HostRetention host ? host.Delay(next) : next * (0.8 + Random.Shared.NextDouble() * 0.4);
            await Task.Delay(delay, time, cancellationToken);
            next = task.Every;
            if (!database.IsAvailable) continue;
            try
            {
                while (await task.RunBatchAsync(cancellationToken)) await Task.Delay(Pause, time, cancellationToken);
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable && task is not HostRetention)
            {
                // Logged by the database. The next round comes.
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailed(logger, task.Name, exception.GetType().Name, (exception as PostgresException)?.SqlState ?? "-");
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Old rows of {Task} could not be deleted: {Error} {State}")]
    private static partial void LogFailed(ILogger logger, string task, string error, string? state);
}
