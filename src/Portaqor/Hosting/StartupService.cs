using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Echo;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Hosting;

/// <summary>
/// Runs all startup checks before the first port opens, and repeats those that wait for something outside.
/// </summary>
internal sealed partial class StartupService(
    PortaqorModel model,
    StartupState state,
    LiveStreams streams,
    IInstance instance,
    Notices notices,
    IEnumerable<IStartupCheck> checks,
    IEnumerable<IEnvironmentCheck> environmentChecks,
    IRedactor redactor,
    TimeProvider time,
    ILogger<StartupService> logger) : IHostedLifecycleService, IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckTime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the check of an environment keeps a new instance out of service. It ends within the start period of the health check of the image.
    /// </summary>
    private readonly TimeSpan _gracePeriod = model.Settings.Startup.GracePeriod;

    // A cancellation can be the first call. PostgreSQL needs the announced job type to queue work after its end.
    private readonly bool _needsAnnouncement = model.Registrations.StoredJobs.Any(job => job.HasEndWork);
    private readonly CancellationTokenSource _stop = new();
    private Task _repeating = Task.CompletedTask;
    private long _startedAt;

    /// <summary>
    /// Whether a balancer should send calls here, which <c>/health/ready</c> answers. The start has finished, and every environment is checked:
    /// an instance that only could answer 503 must not take the place of one that serves. An environment that stays unchecked holds this back for
    /// <see cref="_gracePeriod"/> unless the host requires all environments. Without any checked
    /// environment there is nothing to serve, however long that lasts. An API instance also needs its first event position.
    /// The reader waits for the checks, so only routing waits for the reader.
    /// </summary>
    public bool TakesCalls => state.IsReady
        && (!model.Settings.Workers.Api || (streams.State is not null && (!_needsAnnouncement || instance.Announced.IsCompletedSuccessfully)))
        && (state.IsAllChecked || (!model.Settings.Startup.RequireAllEnvironments && IsLate && model.Sites.Environments.Any(state.IsChecked)));

    /// <summary>
    /// Whether the start is over, which <c>/health/started</c> answers for the health check of a container and whatever waits for it, such as a proxy.
    /// Unlike <see cref="TakesCalls"/> it does not depend on an environment that stays away: without the container behind it, a proxy could not even
    /// tell the pages to try again.
    /// </summary>
    public bool HasStarted => state.IsReady && (state.IsAllChecked || IsLate);

    /// <summary>Whether open checks are more than a start that takes its time.</summary>
    public bool IsLate => time.GetElapsedTime(_startedAt) >= _gracePeriod;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        _startedAt = time.GetTimestamp();
        foreach (var note in RegistrationNotes.Of(model.Require())) LogNote(logger, note);
        var round = await RunAsync(cancellationToken);
        if (round.Errors.Count > 0) throw new PortaqorStartupException(round.Errors);
        if (round.Open.Count > 0) _repeating = RepeatAsync(round.Open, _stop.Token);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync();
        await _repeating;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _stop.Dispose();

    /// <summary>One round of all checks.</summary>
    internal Task<StartupRound> RunAsync(CancellationToken cancellationToken) => RunAsync(
        [
            .. checks.Select(check => new StartupProbe(check.Order, check.Name, null, check.CheckAsync, check.TimeLimit)),
            .. from check in environmentChecks
               from environment in model.Sites.Environments
               select new StartupProbe(check.Order, check.GetType().Name, environment, (report, token) => check.CheckAsync(report, environment, token)),
        ],
        cancellationToken);

    private async Task<StartupRound> RunAsync(IReadOnlyList<StartupProbe> probes, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var waiting = new List<string>();
        var open = new List<StartupProbe>();
        var silent = new HashSet<EnvironmentRuntime>();
        foreach (var group in probes.GroupBy(probe => probe.Order).OrderBy(group => group.Key))
        {
            // The later checks of an environment that does not answer would only wait once more.
            var ready = group.Where(probe => probe.Environment is null || !silent.Contains(probe.Environment)).ToList();
            open.AddRange(group.Except(ready));
            foreach (var (probe, report) in await Task.WhenAll(ready.Select(async probe => (probe, await RunAsync(probe, cancellationToken)))))
            {
                var prefix = probe.Environment is { } environment ? $"{environment.Name}: " : "";
                errors.AddRange(report.Errors.Select(text => prefix + text));
                warnings.AddRange(report.Warnings.Concat(report.Known).Select(text => prefix + text));
                waiting.AddRange(report.WaitingFor.Select(text => prefix + text));
                if (report.Errors.Count + report.WaitingFor.Count > 0) open.Add(probe);
                if (report.WaitingFor.Count > 0 && probe.Environment is not null) silent.Add(probe.Environment);
                notices.Set($"startup/{prefix}{probe.Name}", [.. report.Errors, .. report.WaitingFor, .. report.Warnings], probe.Environment);
            }
        }

        if (open.All(probe => probe.Environment is not null)) state.Complete(open.Select(probe => probe.Environment!));
        if (open.Count == 0) LogReady(logger);
        return new StartupRound(errors, warnings, waiting, open);
    }

    private async Task<StartupReport> RunAsync(StartupProbe probe, CancellationToken cancellationToken)
    {
        var report = new StartupReport();
        var duration = probe.TimeLimit ?? CheckTime;
        using var end = new CancellationTokenSource(duration, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, end.Token);
        try
        {
            // Without WaitAsync a check that ignores its token would hold the start.
            await probe.CheckAsync(report, limit.Token).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            report.Waiting($"{probe.Name} did not finish within {duration.TotalSeconds} {(duration == TimeSpan.FromSeconds(1) ? "second" : "seconds")}.");
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
        {
            report.Waiting($"{probe.Name}: {redactor.Redact(exception.Message)}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            report.Error($"{probe.Name} failed: {exception.GetType().Name}: {redactor.Redact(exception.Message)}");
        }

        return report;
    }

    /// <summary>
    /// Until nothing is open. An error that is found late stays open too: the service must not become ready with it.
    /// </summary>
    private async Task RepeatAsync(IReadOnlyList<StartupProbe> open, CancellationToken cancellationToken)
    {
        try
        {
            while (open.Count > 0)
            {
                await Task.Delay(Pause, time, cancellationToken);
                var round = await RunAsync(open, cancellationToken);
                open = round.Open;
                // The notices are logged only once. Without this line a start that never succeeds would look as if nobody tried any more.
                if (open.Count > 0) LogOpen(logger, (long)time.GetElapsedTime(_startedAt).TotalSeconds, string.Join(' ', round.Errors.Concat(round.Waiting)));
            }
        }
        catch (OperationCanceledException)
        {
            // The service stops.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Note}")]
    private static partial void LogNote(ILogger logger, string note);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup checks are still open after {Seconds} seconds and are repeated: {Reasons}")]
    private static partial void LogOpen(ILogger logger, long seconds, string reasons);

    [LoggerMessage(Level = LogLevel.Information, Message = "All startup checks succeeded.")]
    private static partial void LogReady(ILogger logger);
}

/// <summary>One check, for one environment or for the whole service.</summary>
internal sealed record StartupProbe(int Order, string Name, EnvironmentRuntime? Environment, Func<StartupReport, CancellationToken, Task> CheckAsync, TimeSpan? TimeLimit = null);

/// <summary>What one round of checks found.</summary>
/// <param name="Errors">With the name of the environment, like the other texts.</param>
/// <param name="Warnings">What people should see.</param>
/// <param name="Waiting">What could not be reached.</param>
/// <param name="Open">The checks that must run again.</param>
internal sealed record StartupRound(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, IReadOnlyList<string> Waiting, IReadOnlyList<StartupProbe> Open);
