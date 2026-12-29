using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Claims jobs for the free slots of this instance, keeps their leases, and puts jobs of lost instances back. Each kind of work has one loop.
/// </summary>
internal sealed partial class JobEngine(
    EngineServices services,
    WorkCatalog catalog,
    SiteRegistry sites,
    IInstance instance,
    IChangeSignal signal,
    Notices notices,
    IHostApplicationLifetime lifetime,
    ILogger<JobEngine> logger) : IHostedService, IDisposable
{
    private static readonly UpDownCounter<int> Running = Telemetry.Meter.CreateUpDownCounter<int>("portaqor.jobs.running", "{job}", "Jobs that this instance runs.");
    private static readonly Counter<int> Swept = Telemetry.Meter.CreateCounter<int>("portaqor.jobs.lost_workers", "{job}", "Jobs that ended because their worker was lost.");
    private static readonly Gauge<long> Unknown = Telemetry.Meter.CreateGauge<long>("portaqor.jobs.unknown", "{job}", "Waiting jobs of a type or version that no instance can run.");

    // Hints arrive from all instances. Once full, recheck the whole claim instead of retaining more IDs.
    private const int MostCancelHints = 1024;

    private readonly TimeProvider _time = services.Time;
    private readonly Dictionary<(string Environment, string Site), long> _unknown = [];
    private readonly EngineTimes _times = services.Times;

    // A compact override map, serialized once. Jobs without an override keep the limit they were queued with.
    private readonly byte[] _endAttempts = JsonSerializer.SerializeToUtf8Bytes(
        catalog.Types.Values.Where(type => type.EndAttempts is not null).ToDictionary(type => type.Name, type => type.EndAttempts), PortaqorJson.Plain);

    private readonly WorkerSettings _workers = services.Settings.Workers;
    private readonly bool _isPaused = services.Settings.Paused;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, JobAttempt> _running = [];
    private readonly HashSet<Guid> _cancelDuringClaim = [];
    private readonly HashSet<Task> _tasks = [];
    private readonly Bell _bell = new(services.Time);
    private readonly Bell _leaseBell = new(services.Time);
    private readonly ConnectionAge _connection = new(services.Time);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly List<IDisposable> _subscriptions = [];
    private Task _claims = Task.CompletedTask;
    private Task _others = Task.CompletedTask;

    /// <summary>Claimed jobs of <see cref="AdoptAndStartAsync"/> that do not run yet. They need a slot too.</summary>
    private int _adopting;

    private bool _isStopping;
    private bool _claiming;
    private bool _renewRequested;

    /// <summary>A claim whose answer was lost can have given jobs to this instance that nobody runs. How often it still has to ask for them.</summary>
    private int _lostClaims;
    private long _askLostAfter;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_workers.Worker || _workers.Count == 0) return Task.CompletedTask;
        _subscriptions.Add(signal.Subscribe(Hints.Job, _ => _bell.Ring(), _bell.Ring));
        _subscriptions.Add(signal.Subscribe(Hints.Cancel, id =>
        {
            if (Guid.TryParse(id, out var job)) Cancel(job);
        }));
        _subscriptions.Add(lifetime.ApplicationStopping.Register(BeginStop));
        _claims = Task.Run(ClaimLoopAsync, CancellationToken.None);
        _others = Task.WhenAll(Task.Run(LeaseLoopAsync, CancellationToken.None), Task.Run(SweepLoopAsync, CancellationToken.None));
        return Task.CompletedTask;
    }

    /// <summary>Only waits: the stop began with the signal to the process, long before.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginStop();
        // The last claim can still bring jobs.
        await _claims.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        while (!cancellationToken.IsCancellationRequested)
        {
            Task[] open;
            lock (_lock) open = [.. _tasks];
            if (open.Length == 0) break;
            await Task.WhenAll(open).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await _stopped.CancelAsync();
        await _others.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions) subscription.Dispose();
        _stopping.Dispose();
        _stopped.Dispose();
    }

    private void BeginStop()
    {
        lock (_lock)
        {
            if (_isStopping) return;
            _isStopping = true;
        }

        // Before the list is read: a job that is added later sees the signal itself.
        _stopping.Cancel();
        JobAttempt[] running;
        lock (_lock) running = [.. _running.Values];
        foreach (var attempt in running) attempt.Stop(StopReason.Shutdown);
        if (running.Length > 0) Track(EndStopAsync());
    }

    /// <summary>Handlers that do not stop are left alone in time, so that their jobs are given back before the host ends the process.</summary>
    private async Task EndStopAsync()
    {
        await WaitForAttemptsAsync(_times.ShutdownLimit, attempt => attempt.Abandon());
        // The host waits a little longer than that. What PostgreSQL does not take now, its lease gives back.
        await WaitForAttemptsAsync(_times.Grace, attempt => attempt.GiveUp());

        async Task WaitForAttemptsAsync(TimeSpan time, Action<JobAttempt> end)
        {
            var since = _time.GetTimestamp();
            while (true)
            {
                JobAttempt[] running;
                lock (_lock) running = [.. _running.Values];
                if (running.Length == 0) return;
                if (_time.GetElapsedTime(since) >= time)
                {
                    foreach (var attempt in running) end(attempt);
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), _time);
            }
        }
    }

    private void Cancel(Guid job)
    {
        JobAttempt? attempt;
        lock (_lock)
        {
            // PostgreSQL can commit a claim and then a cancellation before the claim answer reaches this instance.
            if (_claiming && _cancelDuringClaim.Count < MostCancelHints) _cancelDuringClaim.Add(job);
            attempt = _running.GetValueOrDefault(job);
            // Staff can retry a failed job with the same ID. Only the stored flag tells which attempt was cancelled.
            if (attempt?.Lease.Attempt > 1)
            {
                _renewRequested = true;
                _leaseBell.Ring();
                return;
            }
        }
        attempt?.Stop(StopReason.Cancelled);
    }

    // ---- Claims ----

    private async Task ClaimLoopAsync()
    {
        try
        {
            await services.Startup.WaitUntilReadyAsync(_stopping.Token);
            await instance.Announced.WaitAsync(_stopping.Token);
            while (!_stopping.IsCancellationRequested)
            {
                // A claim that is cut off can still have given jobs to this instance, so it is not cancelled at a stop. Its jobs are given back at once.
                lock (_lock) _claiming = true;
                var result = await TryAsync("claim jobs", ClaimAsync);
                lock (_lock)
                {
                    _claiming = false;
                    _cancelDuringClaim.Clear();
                }

                if (result is { } claimed)
                {
                    // Fewer jobs than free slots do not mean that the queue is empty.
                    if (claimed > 0) continue;
                }
                else
                {
                    // Once when PostgreSQL answers again, and once more for a claim that was still on its way.
                    _lostClaims = 2;
                    _askLostAfter = _time.GetTimestamp();
                }

                await _bell.WaitAsync(_times.PollEvery, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // This instance stops.
        }
    }

    /// <returns>Number of jobs that this instance got.</returns>
    private async Task<int> ClaimAsync(CancellationToken cancellationToken)
    {
        if (_lostClaims > 0 && _time.GetTimestamp() >= _askLostAfter) await ClaimLostAsync(cancellationToken);
        int free;
        lock (_lock) free = _workers.Count - _running.Count - _adopting;
        if (free <= 0) return 0;
        var types = catalog.Types.Values;
        NpgsqlParameter[] parameters;
        if (_isPaused)
        {
            parameters =
            [
                DbValue.Of(free), DbValue.Of(instance.Id), DbValue.Of(types.Select(type => type.Name)), DbValue.Of(types.Select(type => type.OldestVersion)),
                DbValue.Of(types.Select(type => type.Version)), DbValue.Of(_times.Lease), DbValue.Json(_endAttempts),
            ];
        }
        else
        {
            // Jobs of an environment whose tables and permissions were never checked stay where they are.
            var open = sites.Sites.Where(site => services.Startup.IsChecked(site.Environment)).ToList();
            if (open.Count == 0 || types.Length == 0) return 0;
            // A site with many long jobs would otherwise hold every slot.
            var share = _workers.RunningPerSite ?? (sites.Sites.Count == 1 ? int.MaxValue : Math.Max(1, (int)(0.75 * instance.LivingSlots)));
            // Work of systems leaves a quarter of the slots for people, and also a quarter of what one site may have. One source takes half of the
            // slots at most, over all its types and sites.
            var mostForSystems = Math.Max(1, (int)(0.75 * instance.LivingSlots));
            var mostForSource = Math.Max(1, instance.LivingSlots / 2);
            var mostForSystemsOfSite = Math.Max(1, (int)(0.75 * Math.Min(share, instance.LivingSlots)));
            parameters =
            [
                DbValue.Of(free), DbValue.Of(instance.Id), DbValue.Of(open.Select(site => site.Environment.Name)), DbValue.Of(open.Select(site => site.Name)),
                DbValue.Of(open.Select(_ => share)), DbValue.Of(types.Select(type => type.Name)), DbValue.Of(types.Select(type => type.OldestVersion)),
                DbValue.Of(types.Select(type => type.Version)), DbValue.Of(types.Select(type => type.AtMostPerSite ?? int.MaxValue)),
                DbValue.Of(_workers.RunningPerContact), DbValue.Of(_workers.RunningPublicPerSite), DbValue.Of(_times.Lease),
                DbValue.Of(mostForSystems), DbValue.Of(mostForSource), DbValue.Of(mostForSystemsOfSite), DbValue.Json(_endAttempts),
            ];
        }

        var sentAt = _time.GetTimestamp();
        var jobs = await services.Database.QueryAsync(
            [(EngineSql.Unsynchronized, []), (EngineSql.Lock, []), (_isPaused ? EngineSql.ClaimPaused : EngineSql.Claim, parameters)], ClaimedJob.Read, cancellationToken);
        await StartClaimAsync(jobs, sentAt, cancellationToken);
        return jobs.Count;
    }

    private async Task ClaimLostAsync(CancellationToken cancellationToken)
    {
        Guid[] known;
        lock (_lock) known = [.. _running.Keys];
        var sentAt = _time.GetTimestamp();
        // The lock waits for a claim that the server still works on.
        var jobs = await services.Database.QueryAsync(
            [(EngineSql.Lock, []), (EngineSql.ClaimLost, [DbValue.Of(instance.Id), DbValue.Of(known), DbValue.Of(_times.Lease)])], ClaimedJob.Read, cancellationToken);
        _lostClaims--;
        _askLostAfter = sentAt + (long)(_times.AskLostAgain.TotalSeconds * _time.TimestampFrequency);
        if (jobs.Count > 0) LogFoundLost(logger, jobs.Count);
        await StartClaimAsync(jobs, sentAt, cancellationToken);
    }

    private async Task StartClaimAsync(List<ClaimedJob> jobs, long claimedAt, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0) return;
        // The claim can spend most of its time waiting for the lock, before PostgreSQL assigns any leases. A slow answer on the network
        // looks the same. Verify ownership and take a fresh lease before running any code, including handlers that never use the context.
        if (_time.GetElapsedTime(claimedAt) >= _times.RenewEvery)
        {
            claimedAt = _time.GetTimestamp();
            var held = await RenewAsync(jobs.Select(job => job.Id), jobs.Select(job => job.Attempt), cancellationToken);
            jobs.RemoveAll(job => !held.ContainsKey(job.Id));
            for (var index = 0; index < jobs.Count; index++)
                if (held[jobs[index].Id]) jobs[index] = jobs[index] with { IsCancelRequested = true };
        }

        List<JobAttempt>? pending = null;
        foreach (var job in jobs)
        {
            if (Start(job, claimedAt) is { } attempt) (pending ??= []).Add(attempt);
        }

        if (pending is not null) Track(CheckCancellationsAsync(pending));
    }

    /// <summary>Returns an attempt only if it needs a cancellation check before starting.</summary>
    private JobAttempt? Start(ClaimedJob job, long claimedAt, bool isAdopted = false)
    {
        var type = catalog.Types.GetValueOrDefault(job.Type);
        if (type is null || job.Version > type.Version || job.Version < type.OldestVersion || sites.Find(job.Site) is not { } site || site.Environment.Name != job.Environment
            || !services.Startup.IsChecked(site.Environment))
        {
            // Only the claim after a lost answer and the one of a paused service return such jobs.
            Track(ReturnAsync(job, _times.RegisterSchedulesEvery, "not_possible_here"));
            return null;
        }

        if (!isAdopted && type.Definition is { } definition && ((definition.SingleKey is not null && !job.IsSingleChecked) || (definition.Exclusive is not null && !job.IsLockChecked)))
        {
            lock (_lock) _adopting++;
            Track(AdoptAndStartAsync(job, definition, site, claimedAt));
            return null;
        }

        JobAttempt attempt;
        bool checkCancel;
        lock (_lock)
        {
            var previous = _running.GetValueOrDefault(job.Id);
            // A failover of PostgreSQL can lose a claim, and then the same job comes twice.
            previous?.Stop(StopReason.Lost);
            attempt = new JobAttempt(services, job, type, site, instance.Id, claimedAt, previous);
            _running[job.Id] = attempt;
            checkCancel = !job.IsCancelRequested && (isAdopted || _cancelDuringClaim.Count == MostCancelHints || _cancelDuringClaim.Contains(job.Id));
        }

        Running.Add(1, LiveMetrics.TagsOf(site));
        if (job.IsCancelRequested) attempt.Stop(StopReason.Cancelled);
        if (_stopping.IsCancellationRequested) attempt.Stop(StopReason.Shutdown);
        if (checkCancel) return attempt;
        Track(RunAsync(attempt));
        return null;
    }

    /// <summary>A job of an instance without <c>OneAtATime</c> or <c>Exclusive</c> runs only when no other work has its key.</summary>
    private async Task AdoptAndStartAsync(ClaimedJob job, Definitions.JobDefinition definition, SiteRuntime site, long claimedAt)
    {
        bool isFree;
        try
        {
            isFree = await services.Singles.TryAdoptAsync(definition, site, job.Id, _stopping.Token);
        }
        catch (Exception exception) when (exception is PortaqorException or OperationCanceledException)
        {
            // Without an answer it must not run. The next claim asks again.
            isFree = false;
        }

        JobAttempt? attempt = null;
        try
        {
            if (!isFree) await ReturnAsync(job, TimeSpan.FromSeconds(10), "one_at_a_time");
            else attempt = Start(job, claimedAt, isAdopted: true);
        }
        finally
        {
            lock (_lock) _adopting--;
        }

        // Nobody could tell a cancellation to the job until now.
        if (attempt is not null) await CheckCancellationsAsync([attempt]);
        else if (!isFree) _bell.Ring();
    }

    private async Task CheckCancellationsAsync(List<JobAttempt> attempts)
    {
        // Check ownership and the stored flag in one round trip, even when the hint set filled up.
        var checkedCount = await TryAsync("check cancellation", token => RenewAllAsync(attempts, token));
        foreach (var attempt in attempts)
        {
            if (checkedCount is null) attempt.Stop(StopReason.Lease);
            Track(RunAsync(attempt));
        }
    }

    private async Task RunAsync(JobAttempt attempt)
    {
        // The next claim does not wait for the start of a handler.
        await Task.Yield();
        await attempt.RunAsync();
        lock (_lock)
        {
            if (_running.GetValueOrDefault(attempt.Lease.JobId) == attempt) _running.Remove(attempt.Lease.JobId);
        }

        Running.Add(-1, LiveMetrics.TagsOf(attempt.Site));
        _bell.Ring();
    }

    /// <summary>Gives a job back that cannot run here now. That is no failure of the job.</summary>
    private async Task ReturnAsync(ClaimedJob job, TimeSpan pause, string reason)
    {
        try
        {
            LogReturned(logger, job.Type, job.Version, job.Id, job.Environment, job.Site, OriginatorText.Of(job.Originator));
            var released = new List<EndedJob>();
            var lease = new JobLease(job.Id, job.Attempt, instance.Id);
            var work = services.Units.Begin(lease);
            // With a pause, or the next claim would return it at once.
            work.Add(WorkPhase.Write, JobSql.GiveBack,
                [DbValue.Of(job.Id), DbValue.Of(pause), DbValue.Of(reason), DbValue.Of(0)], EndedJob.ReadInto(released));
            work.VerifyWith((connection, token) => OwnedJob.IsReleasedAsync(connection, lease, token));
            work.Ring(Hints.Event);
            await work.CommitFinalAsync();
            services.EndedJobs.Write(released);
        }
        catch (Exception exception)
        {
            LogReturnFailed(logger, job.Id, job.Environment, job.Site, OriginatorText.Of(job.Originator), services.Redactor.Describe(exception));
        }
    }

    // ---- Leases ----

    private async Task LeaseLoopAsync()
    {
        var renewing = Task.CompletedTask;
        long? renewedAt = null;
        while (!_stopped.IsCancellationRequested)
        {
            JobAttempt[] running;
            bool requested;
            lock (_lock)
            {
                running = [.. _running.Values];
                requested = _renewRequested && renewing.IsCompleted;
                if (requested) _renewRequested = false;
            }

            // Beside the renewal, because a request to PostgreSQL can hang.
            foreach (var attempt in running) attempt.CheckLease();
            if (running.Length > 0 && renewing.IsCompleted && (requested || renewedAt is null || _time.GetElapsedTime(renewedAt.Value) >= _times.RenewEvery))
            {
                var startedAt = _time.GetTimestamp();
                renewing = RenewAsync();

                async Task RenewAsync()
                {
                    // After an error it is tried again with the next round. The error says nothing about the leases.
                    if (await TryAsync("renew leases", token => RenewAllAsync(running, token)) is not null) renewedAt = startedAt;
                }
            }

            await _leaseBell.WaitAsync(_times.PollEvery, _stopped.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<Dictionary<Guid, bool>> RenewAsync(IEnumerable<Guid> jobs, IEnumerable<int> attempts, CancellationToken cancellationToken) =>
        (await services.Database.QueryAsync(
            EngineSql.Renew, [DbValue.Of(jobs), DbValue.Of(attempts), DbValue.Of(instance.Id), DbValue.Of(_times.Lease)],
            reader => (Id: reader.GetGuid(0), IsCancelRequested: reader.GetBoolean(2)), cancellationToken)).ToDictionary(row => row.Id, row => row.IsCancelRequested);

    private async Task<int> RenewAllAsync(IReadOnlyList<JobAttempt> attempts, CancellationToken cancellationToken)
    {
        var sentAt = _time.GetTimestamp();
        var held = await RenewAsync(attempts.Select(attempt => attempt.Lease.JobId), attempts.Select(attempt => attempt.Lease.Attempt), cancellationToken);
        foreach (var attempt in attempts)
        {
            if (!held.TryGetValue(attempt.Lease.JobId, out var isCancelRequested))
            {
                // Lost, or its end was stored meanwhile. Then nothing listens any more.
                attempt.Stop(StopReason.Lost);
                continue;
            }

            attempt.LeaseRenewed(sentAt);
            // The notification can have been lost.
            if (isCancelRequested) attempt.Stop(StopReason.Cancelled);
        }

        return held.Count;
    }

    // ---- Sweeps ----

    private async Task SweepLoopAsync()
    {
        try
        {
            await services.Startup.WaitUntilReadyAsync(_stopping.Token);
            // A sweep can end a job without claiming it. The trigger must know its end work by then too.
            await instance.Announced.WaitAsync(_stopping.Token);
            long? lookedAt = null;
            while (!_stopping.IsCancellationRequested)
            {
                // Older instances claim such a job half a minute after its start, so this does not wait as the sweeps of leases do.
                await TryAsync("look for jobs without a key", AdoptAsync);
                if (_connection.Value < _times.SweepAfterConnected)
                {
                    await TryAsync("ask PostgreSQL", async token => (await services.Database.QueryAsync("SELECT 1", [], reader => reader.GetInt32(0), token))[0]);
                }
                else
                {
                    await TryAsync("put back jobs of lost workers", token => SweepAsync(EngineSql.SweepLeases, [DbValue.Of(_isPaused)], Swept, token));
                    await TryAsync("continue after waits", ContinueWaitsAsync);
                    await TryAsync("end waits", token => SweepAsync(EngineSql.SweepWaits, [DbValue.Of(_isPaused)], null, token));
                    if (lookedAt is null || _time.GetElapsedTime(lookedAt.Value) >= TimeSpan.FromMinutes(1))
                    {
                        lookedAt = _time.GetTimestamp();
                        await TryAsync("look for unknown jobs", FindUnknownAsync);
                    }
                }

                await Task.Delay(_times.SweepEvery, _time, _stopping.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // This instance stops.
        }
    }

    private async Task<int> SweepAsync(string sql, NpgsqlParameter[] parameters, Counter<int>? counter, CancellationToken cancellationToken)
    {
        var ended = await services.Database.QueryAsync(sql, parameters, EndedJob.Read, cancellationToken);
        if (ended.Count == 0) return 0;
        // Another job can wait for the lock of one of them.
        signal.Ring(Hints.Job);
        signal.Ring(Hints.Event);
        foreach (var of in ended.GroupBy(job => (job.Environment, job.Site)))
            counter?.Add(of.Count(), new TagList { { "environment", of.Key.Environment }, { "site", of.Key.Site } });
        services.EndedJobs.Write(ended);
        return ended.Count;
    }

    private async Task<int> AdoptAsync(CancellationToken cancellationToken)
    {
        var adopted = await services.Singles.AdoptAllAsync(cancellationToken);
        if (adopted > 0) signal.Ring(Hints.Job);
        return adopted;
    }

    private async Task<int> ContinueWaitsAsync(CancellationToken cancellationToken)
    {
        var continued = await services.Database.QueryAsync(EngineSql.ContinueWaits, [DbValue.Of(_isPaused)], reader => reader.GetGuid(0), cancellationToken);
        if (continued.Count == 0) return 0;
        signal.Ring(Hints.Job);
        signal.Ring(Hints.Event);
        return continued.Count;
    }

    /// <summary>During an upgrade such jobs are normal for a short time. Later somebody has to start the version that knows them.</summary>
    private async Task<int> FindUnknownAsync(CancellationToken cancellationToken)
    {
        var groups = await services.Database.QueryAsync(EngineSql.NobodyKnows, [], reader => (
            Environment: reader.GetString(0),
            Site: reader.GetString(1),
            Count: reader.GetInt64(4),
            Text: $"No active instance supports {reader.GetString(2)} version {reader.GetInt32(3)} on {reader.GetString(0)}/{reader.GetString(1)}. "
                + $"{reader.GetInt64(4)} {(reader.GetInt64(4) == 1 ? "job is" : "jobs are")} waiting. Oldest job queued at {reader.GetFieldValue<DateTimeOffset>(5):u}."
                + (services.Registrations.DisabledJobs.ContainsKey(reader.GetString(2)) ? " Portaqor:Disabled switches this job off." : "")), cancellationToken);
        notices.Set("jobs/unknown", [.. groups.Select(group => group.Text)], null); // Each text names its own.
        // A portal that had such jobs before stays in the list, so that its value goes back to 0.
        foreach (var portal in _unknown.Keys.ToList()) _unknown[portal] = 0;
        foreach (var site in sites.Sites) _unknown[(site.Environment.Name, site.Name)] = 0;
        foreach (var group in groups) _unknown[(group.Environment, group.Site)] = _unknown.GetValueOrDefault((group.Environment, group.Site)) + group.Count;
        foreach (var ((environment, site), count) in _unknown)
            Unknown.Record(count, new TagList { { "environment", environment }, { "site", site } });
        return groups.Count;
    }

    // ---- Helpers ----

    /// <summary>One request of the engine with a time limit of its own. Null when it failed; nothing is known about its effect then.</summary>
    private async Task<int?> TryAsync(string what, Func<CancellationToken, Task<int>> run)
    {
        try
        {
            using var limit = new CancellationTokenSource(_times.QueryLimit);
            var result = await run(limit.Token);
            _connection.Answered();
            return result;
        }
        catch (Exception exception)
        {
            // An error is an answer too. Otherwise one statement that always fails would keep the jobs of lost workers for ever. What says that PostgreSQL
            // is away, stops or cannot do the work now arrives as PortaqorException (DatabaseErrors.TryTranslate).
            var isAnswer = exception is PostgresException;
            if (isAnswer) _connection.Answered();
            // An outage is logged once, a mistake in a statement each time.
            if (isAnswer || _connection.Failed()) LogFailed(logger, what, services.Redactor.Describe(exception));
            return null;
        }
    }

    private void Track(Task task)
    {
        lock (_lock) _tasks.Add(task);
        _ = task.ContinueWith(
            done =>
            {
                lock (_lock) _tasks.Remove(done);
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The engine could not {What}. It tries again: {Error}")]
    private static partial void LogFailed(ILogger logger, string what, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Found {Count} jobs of a claim whose answer was lost.")]
    private static partial void LogFoundLost(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Type}, version {Version}, {JobId} of {Environment}/{Site}, {Originator}, cannot run here now and is given back.")]
    private static partial void LogReturned(ILogger logger, string type, int version, Guid jobId, string environment, string site, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} of {Environment}/{Site}, {Originator}, could not be given back. Its lease ends by itself: {Error}")]
    private static partial void LogReturnFailed(ILogger logger, Guid jobId, string environment, string site, string originator, string error);
}
