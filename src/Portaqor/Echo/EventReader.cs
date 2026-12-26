using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <summary>
/// The one reader of events of this instance. Hints wake it, and because a hint can be lost it also reads every second.
/// </summary>
internal sealed class EventReader(
    EventStore store, LiveStreams streams, IChangeSignal signal, StartupState startup, PortaqorSettings settings, IRedactor redactor, TimeProvider time,
    ILogger<EventReader> logger) : BackgroundService
{
    /// <summary>Later than this, pages are told not to rely on events.</summary>
    public static readonly TimeSpan MostDelay = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>Between two questions, also when hints come all the time.</summary>
    private static readonly TimeSpan ShortPause = TimeSpan.FromMilliseconds(20);

    /// <summary>A failover behind a pooler shows only in the start.</summary>
    private static readonly TimeSpan FindStartEvery = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _hints = new(0);
    private EventStart? _start;
    private bool _isStartKnown;
    private long _startFoundAt;

    public override void Dispose()
    {
        base.Dispose();
        _hints.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only an instance that serves pages has streams.
        if (!settings.Workers.Api) return;
        await startup.WaitUntilReadyAsync(stoppingToken);
        using var subscription = signal.Subscribe(Hints.Event, _ => _hints.Release(), () => _hints.Release());
        var lastSuccess = time.GetTimestamp();
        var hasFailed = false;
        while (true)
        {
            var began = time.GetTimestamp();
            TimeSpan pause;
            try
            {
                pause = await ReadAsync(stoppingToken);
                lastSuccess = time.GetTimestamp();
                if (hasFailed) EchoLog.ReadsAgain(logger);
                hasFailed = false;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                if (!hasFailed) EchoLog.ReadFailed(logger, redactor.Describe(exception));
                hasFailed = true;
                // The next connection can lead to another server.
                _isStartKnown = false;
                pause = Pause;
                // Others may still write events that this instance does not see.
                if (time.GetElapsedTime(lastSuccess) > MostDelay) await streams.SetDelayedAsync(true, stoppingToken);
            }

            await _hints.WaitAsync(pause, stoppingToken);
            if (time.GetElapsedTime(began) is var elapsed && elapsed < ShortPause && pause > TimeSpan.Zero) await Task.Delay(ShortPause - elapsed, time, stoppingToken);
            // All hints so far are answered by the next question.
            while (_hints.Wait(0, CancellationToken.None)) { }
        }
    }

    /// <summary>One round. Returns how long to wait for a hint before the next one.</summary>
    private async Task<TimeSpan> ReadAsync(CancellationToken cancellationToken)
    {
        if (!_isStartKnown || time.GetElapsedTime(_startFoundAt) > FindStartEvery) await FindStartAsync(cancellationToken);
        var page = await store.ReadAsync(streams.State!.Position, cancellationToken);
        if (page.IsForeign || page.Epoch != _start!.Epoch)
        {
            if (page.IsForeign) await store.BeginEpochAsync(page.Epoch, cancellationToken);
            _isStartKnown = false;
            return TimeSpan.Zero;
        }

        await streams.DeliverAsync(page.Events, cancellationToken);
        var isBehind = page.Events.Count == EventStore.Most;
        await streams.SetDelayedAsync(page.Waiting > MostDelay || (isBehind && page.Events[^1].Age > MostDelay), cancellationToken);
        if (isBehind) return TimeSpan.Zero;
        // Usually another short transaction is still open, and no hint tells when it ends. The longer it lasts, the less often it is asked.
        return page.Waiting is { } waiting ? TimeSpan.FromTicks(Math.Clamp(waiting.Ticks / 10, ShortPause.Ticks, Pause.Ticks)) : Pause;
    }

    private async Task FindStartAsync(CancellationToken cancellationToken)
    {
        var found = await store.FindStartAsync(cancellationToken);
        if (_start is null && settings.Paused)
        {
            // The service starts paused after a restore, and the rows of the backup have numbers that this server may give out again.
            await store.BeginEpochAsync(found.Epoch, cancellationToken);
            found = await store.FindStartAsync(cancellationToken);
        }

        if (_start?.Mark != found.Mark)
        {
            if (_start is not null) EchoLog.HistoryChanged(logger);
            await streams.RestartAsync(found.Mark, found.Position, cancellationToken);
        }

        (_start, _isStartKnown, _startFoundAt) = (found, true, time.GetTimestamp());
    }
}
