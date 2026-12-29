using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Vestige;

namespace Portaqor.Traverse;

/// <summary>
/// One attempt of one job, from the claim until its end is stored. The handler runs beside it: whatever the handler does or ignores, the attempt
/// ends, and its gate lets nothing pass afterwards.
/// </summary>
internal sealed partial class JobAttempt : IDisposable
{
    private readonly EngineServices _services;
    private readonly ClaimedJob _job;
    private readonly WorkType _type;
    private readonly SiteRuntime _site;
    private readonly JobAttempt? _previous;
    private readonly JobRun _run;
    private readonly long _startedAt;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _abandoned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Bell _gaveUp;
    private CallState? _call;
    private Task _handler = Task.CompletedTask;
    private StopReason _reason;
    private Exception? _closed;
    private string? _refusal;
    private Guid? _intention;
    private long _leaseSince;
    private bool _isOver;
    private volatile bool _hasGivenUp;

    /// <param name="services">Shared by all attempts.</param>
    /// <param name="job">As claimed.</param>
    /// <param name="type">Its type.</param>
    /// <param name="site">Its site.</param>
    /// <param name="instance">This instance, which owns it.</param>
    /// <param name="claimedAt"><see cref="TimeProvider.GetTimestamp"/> from before the claim was sent.</param>
    /// <param name="previous">An older attempt of the same job that this instance still runs. It must end first.</param>
    public JobAttempt(EngineServices services, ClaimedJob job, WorkType type, SiteRuntime site, Guid instance, long claimedAt, JobAttempt? previous)
    {
        _services = services;
        _job = job;
        _type = type;
        _site = site;
        _previous = previous;
        _leaseSince = claimedAt;
        _startedAt = services.Time.GetTimestamp();
        Lease = new JobLease(job.Id, job.Attempt, instance);
        _run = new JobRun(services, Lease, () => WhyStopped) { FileId = job.FileId, CreatedAt = job.CreatedAt, Cancelled = () => Stop(StopReason.Cancelled) };
        _gaveUp = new Bell(services.Time);
    }

    public JobLease Lease { get; }

    /// <summary>For the handler: whether the job goes on.</summary>
    private JobStop WhyStopped
    {
        get
        {
            lock (_lock)
            {
                return _reason switch
                {
                    StopReason.None => JobStop.None,
                    StopReason.Cancelled => JobStop.Cancelled,
                    StopReason.TimeLimit => JobStop.TimeLimit,
                    StopReason.Denied => JobStop.AccessLost,
                    _ => JobStop.GoesOn,
                };
            }
        }
    }

    private bool IsLeaseOver => _services.Time.GetElapsedTime(Volatile.Read(ref _leaseSince)) > _services.Times.StopAfter;

    /// <summary>The database has confirmed the lease.</summary>
    /// <param name="sentAt"><see cref="TimeProvider.GetTimestamp"/> from before the question was sent.</param>
    public void LeaseRenewed(long sentAt) => Volatile.Write(ref _leaseSince, sentAt);

    /// <summary>Called every second: stops the handler when the lease was not renewed for too long.</summary>
    public void CheckLease()
    {
        if (IsLeaseOver) Stop(StopReason.Lease);
    }

    /// <summary>Asks the handler to stop, or makes it stop. The first reason decides how the attempt ends. Returns at once.</summary>
    /// <param name="reason">Why.</param>
    /// <param name="refusal">For <see cref="StopReason.Denied"/>: for the timeline.</param>
    public void Stop(StopReason reason, string? refusal = null)
    {
        // A shutdown and a cancellation only ask: the handler may still store what it has done.
        var isAsked = reason is StopReason.Cancelled or StopReason.Shutdown;
        lock (_lock)
        {
            if (_isOver) return;
            if (_reason is StopReason.None) (_reason, _refusal) = (reason, refusal);
            // From now on nothing leaves for other systems, also when the handler ignores its token. First this and then the token: a handler that
            // hears of the stop at once could still store a step.
            if (!isAsked)
            {
                Close(reason switch
                {
                    StopReason.TimeLimit => new OperationCanceledException("The time limit of the attempt is over."),
                    StopReason.Denied => new PortaqorException(ErrorCode.Denied, "The access of the originator has ended."),
                    StopReason.AccessUnknown => new PortaqorException(ErrorCode.Unavailable, "It is not known whether the originator still has access."),
                    _ => new JobLostException(),
                });
            }

            // Not Cancel: it would run code of the handler on the thread of the caller.
            _ = _stop.CancelAsync();
        }

        if (!isAsked) _ = AbandonLaterAsync();
    }

    /// <summary>The time of a shutdown is over: the handler is left alone, and the job is given back.</summary>
    public void Abandon() => _abandoned.TrySetResult();

    /// <summary>The process ends. The attempt stops trying to store its end; the lease ends by itself.</summary>
    public void GiveUp()
    {
        Abandon();
        _hasGivenUp = true;
        _gaveUp.Ring();
    }

    /// <summary>Runs the attempt and stores its end. Never throws.</summary>
    public async Task RunAsync()
    {
        using var activity = StartActivity();
        var scope = _services.Scopes.CreateAsyncScope();
        CallState? call = null;
        try
        {
            call = _services.Calls.Create(CreateStart(scope.ServiceProvider));
            using var logs = call.BeginLogScope();
            Open(call);
            var end = await ExecuteAsync(call);
            Close(new InvalidOperationException("The attempt has ended. Await everything that a handler starts before it returns."));
            await _run.Reports.EndAsync();
            end = await StoreAsync(call, end);
            _services.Journal.Completed(call, null, end.Outcome, end.Error);
        }
        catch (Exception exception)
        {
            // A mistake in Portaqor. Nobody renews the lease any more, so the job continues elsewhere. The staff page keeps only lines of a call.
            using var logs = call?.BeginLogScope();
            LogBroken(_services.Logger, _job.Type, _job.Id, _site.Environment.Name, _site.Name, OriginatorText.Of(_job.Originator, _job.VisitorKeyHash), _services.Redactor.Describe(exception));
        }
        finally
        {
            Close(new JobLostException());
            lock (_lock) _isOver = true;
            _ = DisposeAfterHandlerAsync(scope, call);
        }
    }

    public SiteRuntime Site => _site;

    public void Dispose() => _stop.Dispose();

    private Activity? StartActivity()
    {
        // The span of the start may be days old, so it is linked and not continued.
        ActivityLink[] links = _job.TraceId is { Length: 32 } trace && trace.All(char.IsAsciiHexDigitLower)
            ? [new ActivityLink(new ActivityContext(ActivityTraceId.CreateFromString(trace), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None))]
            : [];
        return Telemetry.Source.StartActivity(WorkCatalog.Label(_job.Type), ActivityKind.Consumer, parentContext: default, links: links);
    }

    private CallStart CreateStart(IServiceProvider services) => new()
    {
        Kind = _type.Kind,
        Name = WorkCatalog.Label(_job.Type),
        Site = _site,
        Sites = FindSites(),
        Originator = _job.Originator,
        VisitorKeyHash = _job.VisitorKeyHash,
        Reference = _job.Reference,
        Information = _job.Context.Information,
        EventId = _job.Context.EventId,
        Schedule = _job.Context.Schedule,
        Services = services,
        Definition = _type.Definition,
        Run = _run,
    };

    /// <summary>
    /// A retry cannot gain sites added to the caller, schedule or job since it was queued.
    /// If the original site is no longer allowed, build the call for its audit and deny it before the handler.
    /// </summary>
    private IReadOnlyList<SiteRuntime> FindSites()
    {
        var name = _job.Originator.Name ?? "";
        var registered = _job.Originator.Kind switch
        {
            OriginatorKind.Schedule => _services.Registrations.Schedules.GetValueOrDefault(name)?.Sites ?? [],
            // Outgoing deliveries and the work after an end belong to Portaqor, not to an incoming caller.
            OriginatorKind.System when _type.Kind is not (CallKind.Webhook or CallKind.Ended) => _services.Registrations.Callers.GetValueOrDefault(name)?.Sites ?? [],
            _ => null,
        };
        if (registered is null) return [_site];
        if (!registered.Contains(_site) || !Allowed(_site)) return [];
        return [_site, .. registered.Where(site => site != _site && Allowed(site))];

        bool Allowed(SiteRuntime site) => (_job.Context.Sites?.Contains(site.Name, StringComparer.Ordinal) ?? true)
            && (_type.Definition?.Sites.Contains(site) ?? true);
    }

    private void Open(CallState call)
    {
        lock (_lock)
        {
            _call = call;
            _run.Call = call;
            call.Gate.Check = () => IsLeaseOver ? new JobLostException() : null;
            if (_closed is { } reason) call.Gate.Close(reason);
        }
    }

    private void Close(Exception reason)
    {
        lock (_lock)
        {
            _closed ??= reason;
            _call?.Gate.Close(reason);
        }
    }

    private async Task AbandonLaterAsync()
    {
        await Task.Delay(_services.Times.Grace, _services.Time);
        // A timeout or refusal can also race the acknowledgement of a committed wait. Its audit still belongs to this attempt.
        await _run.PendingWaits;
        Abandon();
    }

    /// <summary>Until the handler ends, or nobody waits for it any more.</summary>
    private async Task<AttemptEnd> ExecuteAsync(CallState call)
    {
        await using var limit = _services.Time.CreateTimer(_ => Stop(StopReason.TimeLimit), null, _type.TimeLimit, Timeout.InfiniteTimeSpan);
        using var watching = new CancellationTokenSource();
        // On a thread of its own, so that a handler that blocks cannot stop the attempt from ending.
        var handler = Task.Run(() => RunHandlerAsync(call, watching.Token));
        Volatile.Write(ref _handler, handler);
        await Task.WhenAny(handler, _run.Suspended, _abandoned.Task);
        await watching.CancelAsync();
        if (!handler.IsCompleted)
        {
            // Its exception is of no interest any more, but it must not count as unobserved.
            _ = handler.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (!_run.Suspended.IsCompleted) LogDeaf(_services.Logger, _job.Type, _job.Id);
        }

        return Decide(handler);
    }

    /// <summary>What happens before the handler, and the handler.</summary>
    private async Task<WorkResult> RunHandlerAsync(CallState call, CancellationToken watching)
    {
        var stop = _stop.Token;
        if (_previous is not null)
        {
            // Its writes carry the same names as ours, so they must be over.
            await Volatile.Read(ref _previous._handler).WaitAsync(_services.Times.QueryLimit, _services.Time, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        stop.ThrowIfCancellationRequested();
        if (call.Sites.Count == 0) throw new PortaqorException(ErrorCode.Denied, $"The originator is no longer registered on {_site.Name}.");
        if (_type.Definition is { } definition)
        {
            await PrepareAsync(call, definition, stop);
            _ = WatchAccessAsync(call, definition, watching);
            if (definition.AuditRequired) await StoreIntentionAsync(call, stop);
        }

        // The worker may have been suspended between the claim and the handler.
        call.Gate.ThrowIfClosed();
        var attempt = new WorkAttempt(call, _job.Version, _job.Input, _job.Failures, _job.MaxFailures) { EventJob = _job.Context.EventJob };
        return await _type.RunAsync(attempt, stop);
    }

    /// <summary>Binds the input, decides about the access and opens the file.</summary>
    private async Task PrepareAsync(CallState call, JobDefinition definition, CancellationToken cancellationToken)
    {
        // The registration can have changed since the start. What does not exist on a site has no rule there.
        if (!definition.Sites.Contains(_site)) throw new PortaqorException(ErrorCode.Denied, $"{definition.Label} is not registered on {_site.Name}.");
        if (!definition.MatchesPublicStart(call.Originator.Kind, _job.Context.PublicStart))
            throw new PortaqorException(ErrorCode.Denied, $"{definition.Label} changed its Public setting.");
        var input = definition.ReadStored(_job.Version, _job.Input, call.Services);
        call.Input = input;
        // A schedule queues the job directly. Its first worker must pass AllowStart before any handler code, even when a previous
        // worker was lost during the check. A child of a schedule has already passed it when the parent started the child.
        var start = definition.Start != definition.Data && _job.Originator.Kind == OriginatorKind.Schedule
            && !_job.Context.ScheduleChild && !_job.Context.ScheduleStarted;
        // A replacement must not reuse the decision cached before staff queued it.
        call.Allow(await _services.Access.DecideAsync(call, definition, input, _job.Record, fresh: _job.IsResubmission, cancellationToken, isStart: start));
        if (start)
            await call.SaveNowAsync(work => work.Add(WorkPhase.Write,
                "UPDATE portaqor.job SET context = jsonb_set(context, '{scheduleStarted}', 'true') WHERE id = $1", [DbValue.Of(_job.Id)]), cancellationToken);
        if (_job.FileId is { } file) call.SetFile(await _services.Files.OpenAsync(call, file, cancellationToken));
        if (call.IsDetailed && definition.Logs is { } fields && call.Logger.IsEnabled(LogLevel.Information))
        {
            var text = _services.Redactor.Redact(JsonSerializer.Serialize(fields(input), PortaqorJson.Plain));
            LogInput(call.Logger, text);
        }
    }

    /// <summary>With required audit the entry exists before anything happens. When it cannot be stored, nothing runs.</summary>
    private async Task StoreIntentionAsync(CallState call, CancellationToken cancellationToken)
    {
        var entry = AuditEntry.For(call);
        var work = _services.Units.Begin(Lease);
        _services.Audit.AddIntention(work, entry);
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        await call.CommitAsync(work, cancellationToken);
        _intention = entry.Id;
    }

    /// <summary>Asks every 30 seconds whether the originator still has access.</summary>
    private async Task WatchAccessAsync(CallState call, JobDefinition definition, CancellationToken cancellationToken)
    {
        // A visitor has no access that could end.
        if (call.IsPublic) return;
        var times = _services.Times;
        var pause = times.CheckAccessEvery;
        long? heldSince = null;
        while (true)
        {
            await Task.Delay(pause, _services.Time, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (cancellationToken.IsCancellationRequested) return;
            try
            {
                using var slow = new CancellationTokenSource(times.AccessTimeLimit, _services.Time);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, slow.Token);
                // Without WaitAsync a rule of the consumer that ignores its token would let the job go on unchecked.
                var decision = await _services.Access.DecideAgainAsync(call, definition, call.Input!, _job.Record, limit.Token).WaitAsync(limit.Token);
                if (!decision.IsAllowed)
                {
                    Stop(StopReason.Denied, decision.Reason);
                    return;
                }

                call.Renew(decision);
                call.Gate.Open();
                heldSince = null;
                pause = times.CheckAccessEvery;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // No answer is no refusal, but nothing leaves until there is one.
                call.Gate.Hold();
                if (heldSince is null) LogAccessUnknown(_services.Logger, _job.Id, _services.Redactor.Describe(exception));
                heldSince ??= _services.Time.GetTimestamp();
                if (_services.Time.GetElapsedTime(heldSince.Value) >= times.HoldAccess)
                {
                    Stop(StopReason.AccessUnknown);
                    return;
                }

                pause = times.CheckAccessEvery / 10;
            }
        }
    }

    private AttemptEnd Decide(Task<WorkResult> handler)
    {
        if (_run.Suspended.IsCompleted) return new AttemptEnd.Waits(_run.EndedCancelled);
        StopReason reason;
        string? refusal;
        lock (_lock) (reason, refusal) = (_reason, _refusal);
        var error = handler.IsFaulted ? handler.Exception.InnerException : null;
        switch (reason)
        {
            case StopReason.Lost:
                return new AttemptEnd.Lost { Error = error };
            case StopReason.Cancelled:
                return new AttemptEnd.Finished("cancelled");
            case StopReason.Denied:
                return Denied(refusal, null);
            case StopReason.TimeLimit:
                return Fail("time_limit", AttemptEnd.Explain("reason", "time_limit", _services.Redactor), error);
            case StopReason.Lease:
                return new AttemptEnd.GivenBack("database", TimeSpan.Zero);
            case StopReason.AccessUnknown:
                return new AttemptEnd.GivenBack("access_unknown", Pause(null));
        }

        if (!handler.IsCompleted) return new AttemptEnd.GivenBack("shutdown", TimeSpan.Zero);
        if (handler.IsCompletedSuccessfully) return Succeed(handler.Result);
        var end = Fail(handler.IsCanceled ? new OperationCanceledException() : error!);
        // A handler that is asked to stop fails in many ways, for example with a broken request. That is no failure of the job.
        return reason is StopReason.Shutdown && end is AttemptEnd.Failed ? new AttemptEnd.GivenBack("shutdown", TimeSpan.Zero) { Error = error } : end;
    }

    private AttemptEnd Succeed(WorkResult result)
    {
        if (result.Failure is { } failure)
            return Fail("failed", AttemptEnd.Explain("error", failure, _services.Redactor), new InvalidOperationException(failure), result.Finish);
        return new AttemptEnd.Finished(_run.HasItemFailures ? "partly_succeeded" : "succeeded", Result: result.Result, Finish: result.Finish);
    }

    /// <summary>What an exception means, as <see cref="WorkType.RunAsync"/> describes it.</summary>
    private AttemptEnd Fail(Exception error) => error switch
    {
        JobLostException => IsLeaseOver ? new AttemptEnd.GivenBack("database", TimeSpan.Zero) { Error = error } : new AttemptEnd.Lost { Error = error },
        PermanentJobException { Code: var code } when Disclosure != FailureDisclosure.Full =>
            new AttemptEnd.Finished("failed", code ?? "failed", Detail: PrivateFailure(error)) { Error = error },
        PermanentJobException { Code: var code } => new AttemptEnd.Finished("failed", code ?? "failed", Detail: AttemptEnd.Explain("message", error.Message, _services.Redactor, PageFailure.Of(error, Disclosure))) { Error = error },
        PortaqorException { Code: ErrorCode.Invalid } when Disclosure != FailureDisclosure.Full =>
            new AttemptEnd.Finished("failed", "invalid", Detail: PrivateFailure(error)) { Error = error },
        PortaqorException { Code: ErrorCode.Invalid, Fields: { Count: > 0 } fields } refused =>
            new AttemptEnd.Finished("failed", "invalid", Detail: AttemptEnd.Refuse(Explain(refused), fields, _services.Redactor, PageFailure.Of(refused))) { Error = error },
        PortaqorException { Code: ErrorCode.Invalid } => new AttemptEnd.Finished("failed", "invalid", Detail: Describe(error)) { Error = error },
        PortaqorException { Code: ErrorCode.Denied } => Denied(error.Message, error),
        PortaqorException { Code: ErrorCode.Unavailable } unavailable => new AttemptEnd.GivenBack("unavailable", Pause(unavailable.RetryAfter)) { Error = error },
        CommitUnknownException => new AttemptEnd.GivenBack("database", Pause(null)) { Error = error },
        PortaqorException { Code: var code } known => Fail(ErrorCodes.Text(code), Describe(error), error) with { RetryAfter = known.RetryAfter },
        _ => Fail("failed", Describe(error), error),
    };

    private FailureDisclosure Disclosure => _type.Definition?.FailureDisclosure ?? _type.FailureDisclosure;

    private byte[] PrivateFailure(Exception error) =>
        AttemptEnd.Explain("error", "Failure details withheld by the registration.", _services.Redactor, PageFailure.Of(error, Disclosure));

    /// <summary>For staff: where it was thrown, with the reason that the log leaves out.</summary>
    private string Explain(PortaqorException refused) =>
        _services.Redactor.Describe(refused).Replace(refused.Message, EnteredValues.Explain(refused, _call?.Entered ?? []), StringComparison.Ordinal);

    private AttemptEnd.Failed Fail(string code, byte[]? detail, Exception? error, Action<UnitOfWork>? finish = null) =>
        // The database decides the same way: nobody else changes the count while the job is ours.
        new(code, detail, _job.Failures + 1 >= _job.MaxFailures, finish) { Error = error };

    private AttemptEnd.Finished Denied(string? reason, Exception? error) =>
        new("denied", "denied", Detail: error is not null && Disclosure != FailureDisclosure.Full
            ? PrivateFailure(error)
            : AttemptEnd.Explain("reason", reason ?? "The access of the originator has ended.", _services.Redactor, PageFailure.Of(error))) { Error = error };

    private byte[] Describe(Exception error) => Disclosure == FailureDisclosure.Full
        ? AttemptEnd.Explain("error", _services.Redactor.Describe(error), _services.Redactor, PageFailure.Of(error))
        : PrivateFailure(error);

    /// <summary>
    /// Before the next attempt of a job that has to wait for something else: what the other side asks for, or 5 seconds that double up to 45 seconds,
    /// so that work goes on within a minute after the other side has returned. A random part keeps many jobs from coming back at the same moment.
    /// </summary>
    private TimeSpan Pause(TimeSpan? asked)
    {
        var pause = asked ?? TimeSpan.FromSeconds(Math.Min(45, 5 * Math.Pow(2, Math.Min(_job.Deferrals, 10))));
        return pause * (1 + 0.2 * Random.Shared.NextDouble());
    }

    /// <summary>Before the next attempt after a failure: what the handler asks for, or the delay of the job.</summary>
    private TimeSpan RetryDelay(TimeSpan? asked)
    {
        if (asked is not null) return Pause(asked);
        var delay = _type.Delays[Math.Min(_job.Failures, _type.Delays.Count - 1)];
        return delay * (1 + _type.Jitter * (2 * Random.Shared.NextDouble() - 1));
    }

    /// <summary>Stores the end, however long PostgreSQL is away: the work is done, and the lease protects it until somebody else has the job.</summary>
    /// <returns>The end that was stored.</returns>
    private async Task<AttemptEnd> StoreAsync(CallState call, AttemptEnd end)
    {
        var mayBeStored = false;
        while (true)
        {
            var released = new List<EndedJob>();
            try
            {
                if (CreateUnitOfWork(call, end, released) is not { } work) return end;
                await call.CommitFinalAsync(work);
                if (_job.FileId is { } file) await _services.Files.ReleaseAsync(file);
                _services.EndedJobs.Write(released);
                return end;
            }
            catch (JobLostException exception)
            {
                // The fence also refuses a job that an earlier try gave up, whose answer was lost.
                if (mayBeStored)
                {
                    try
                    {
                        if (await IsStoredAsync())
                        {
                            LogStoredBefore(_services.Logger, _job.Type, _job.Id, end.Outcome);
                            if (_job.FileId is { } kept) await _services.Files.ReleaseAsync(kept);
                            return end;
                        }
                    }
                    catch (PortaqorException unreachable) when (unreachable.Code is ErrorCode.Unavailable)
                    {
                        LogNotStored(_services.Logger, _job.Type, _job.Id, end.Outcome, _services.Redactor.Describe(unreachable));
                        await _gaveUp.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
                        if (_hasGivenUp) return end;
                        continue;
                    }
                }

                LogLost(_services.Logger, _job.Type, _job.Id, end.Outcome);
                return new AttemptEnd.Lost { Error = exception };
            }
            catch (Exception exception) when (exception is CommitUnknownException or PortaqorException { Code: ErrorCode.Unavailable })
            {
                mayBeStored |= exception is CommitUnknownException;
                LogNotStored(_services.Logger, _job.Type, _job.Id, end.Outcome, _services.Redactor.Describe(exception));
                await _gaveUp.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
                if (_hasGivenUp) return end;
            }
            catch (Exception exception) when (end is not AttemptEnd.Failed { Finish: null })
            {
                // PostgreSQL refuses something in it, for example a result that is too large. Without the parts of the handler it can be stored.
                _run.Reports.Forget();
                end = Fail("failed", Describe(exception), exception);
            }
        }
    }

    /// <summary>Whether this attempt has given the job up itself: it has left it, and no sweep took it for a job without a worker.</summary>
    private async Task<bool> IsStoredAsync() =>
        (await _services.Database.QueryAsync(
            """
            SELECT EXISTS (SELECT 1 FROM portaqor.job WHERE id = $1 AND NOT (attempt = $2 AND worker_id = $3 AND state = 'running'))
               AND NOT EXISTS (SELECT 1 FROM portaqor.job_timeline WHERE job_id = $1 AND attempt = $2 AND kind = 'worker_lost')
            """,
            [DbValue.Of(Lease.JobId), DbValue.Of(Lease.Attempt), DbValue.Of(Lease.InstanceId)], reader => reader.GetBoolean(0), CancellationToken.None))[0];

    /// <summary>Null when nothing is left to store.</summary>
    private UnitOfWork? CreateUnitOfWork(CallState call, AttemptEnd end, List<EndedJob> released)
    {
        var id = DbValue.Of(_job.Id);
        var duration = DbValue.Of((int)_services.Time.GetElapsedTime(_startedAt).TotalMilliseconds);
        // A job that waited is not in this attempt any more, and only its audit is open.
        var work = _services.Units.Begin(end is AttemptEnd.Waits ? null : Lease);
        switch (end)
        {
            case AttemptEnd.Lost:
            case AttemptEnd.Waits { Cancelled: false } when _intention is null:
                return null;
            case AttemptEnd.Waits:
                work.VerifyWith(static (_, _) => Task.FromResult(false));
                break;
            case AttemptEnd.Finished finished:
                _run.Reports.AddLast(work);
                work.Add(WorkPhase.Write, JobSql.Finish,
                    [id, DbValue.Of(finished.State), DbValue.Json(finished.Result), DbValue.Of(finished.Code), DbValue.Json(finished.Detail), duration,
                        DbValue.Json(finished.State == "partly_succeeded" && Disclosure == FailureDisclosure.Full ? _run.ItemFailures : null)]);
                finished.Finish?.Invoke(work);
                break;
            case AttemptEnd.Failed failed:
                _run.Reports.AddLast(work);
                work.Add(WorkPhase.Write, JobSql.Failed, [id, DbValue.Of(failed.Code), DbValue.Json(failed.Detail), DbValue.Of(RetryDelay(failed.RetryAfter)), duration], EndedJob.ReadInto(released));
                failed.Finish?.Invoke(work);
                break;
            case AttemptEnd.GivenBack given:
                _run.Reports.AddLast(work);
                work.Add(WorkPhase.Write, JobSql.GiveBack, [id, DbValue.Of(given.Delay), DbValue.Of(given.Reason), duration], EndedJob.ReadInto(released));
                if (given.Delay == TimeSpan.Zero) work.Ring(Hints.Job);
                break;
        }

        if (end is not AttemptEnd.Waits)
        {
            // Another job can wait for the lock of this one.
            if (_type.Definition?.Exclusive is not null) work.Ring(Hints.Job);
            work.Ring(Hints.Event);
            work.VerifyWith((connection, token) => OwnedJob.IsReleasedAsync(connection, Lease, token));
        }

        // With required audit each attempt that reached its handler has an entry already. Otherwise only the end of the job gets one.
        if (_intention is { } intention) _services.Audit.AddOutcome(work, intention, end.Outcome, call.AuditNotes);
        else if (end is AttemptEnd.Finished or AttemptEnd.Failed { IsLast: true } or AttemptEnd.Waits { Cancelled: true })
            _services.Audit.AddComplete(work, AuditEntry.For(call), end.Outcome, call.AuditNotes);
        return work;
    }

    /// <summary>A handler that ignores its token still uses the services of its scope.</summary>
    private async Task DisposeAfterHandlerAsync(AsyncServiceScope scope, CallState? call)
    {
        try
        {
            await _handler.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await scope.DisposeAsync();
            Dispose();
        }
        catch (Exception exception)
        {
            using var logs = call?.BeginLogScope();
            LogDisposeFailed(_services.Logger, _job.Type, _job.Id, _site.Environment.Name, _site.Name, OriginatorText.Of(_job.Originator, _job.VisitorKeyHash), _services.Redactor.Describe(exception));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Input {Input}")]
    private static partial void LogInput(ILogger logger, string input);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The handler of job {Type} {JobId} did not stop when it was asked to. It is left alone, and its result will be ignored.")]
    private static partial void LogDeaf(ILogger logger, string type, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "It cannot be found out whether the originator of job {JobId} still has access. The job is held: {Error}")]
    private static partial void LogAccessUnknown(ILogger logger, Guid jobId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Type} {JobId} ended here as {Outcome}, but it belongs to another worker now. Nothing was stored.")]
    private static partial void LogLost(ILogger logger, string type, Guid jobId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "The end of job {Type} {JobId} as {Outcome} was stored by an earlier try whose answer was lost.")]
    private static partial void LogStoredBefore(ILogger logger, string type, Guid jobId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The end of job {Type} {JobId} as {Outcome} could not be stored yet: {Error}")]
    private static partial void LogNotStored(ILogger logger, string type, Guid jobId, string outcome, string error);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The attempt of job {Type} {JobId} of {Environment}/{Site}, {Originator}, broke. The job continues when its lease has ended: {Error}")]
    private static partial void LogBroken(ILogger logger, string type, Guid jobId, string environment, string site, string originator, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The services of job {Type} {JobId} of {Environment}/{Site}, {Originator}, could not be disposed: {Error}")]
    private static partial void LogDisposeFailed(ILogger logger, string type, Guid jobId, string environment, string site, string originator, string error);
}
