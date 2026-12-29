using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>
/// A job of an <see cref="EngineDouble"/>. Each <see cref="RunAsync"/> is one run of its handler from the top. Steps that are finished give their
/// stored result, and a wait ends the run.
/// </summary>
public sealed class JobDouble
{
    /// <summary>A job without its own number of attempts for the work after an end.</summary>
    private const int DefaultEndAttempts = 10;

    private const int MostOpenInputs = 100;

    private readonly Lock _lock = new();
    private readonly EngineDouble _engine;
    private readonly JobDefinition _definition;
    private readonly byte[] _input;
    private readonly JobDouble? _ends;
    private readonly List<StoredInput> _inputs = [];
    private readonly Dictionary<string, (byte[] Json, DateTimeOffset At)> _steps = [];
    private readonly HashSet<string> _loseAfter = [];
    private readonly List<StoredProgress> _progress = [];
    private MemoryRun? _run;
    private Wait? _wait;
    private bool _cancelRequested;
    private bool _isTooLateToCancel;
    private byte[]? _result;

    internal JobDouble(EngineDouble engine, JobDefinition definition, byte[] input, CallDouble call, JobDouble? ends = null)
    {
        (_engine, _definition, _input, Call, _ends) = (engine, definition, input, call, ends);
        CreatedAt = engine.Now;
        HasFile = call.File is not null && ends is null;
    }

    internal JobDouble Reuse(object input, PageFile? file)
    {
        if (_definition.WhenRunning == WhenRunning.Reuse) return this;
        if (_definition.WhenRunning == WhenRunning.Refuse || !JobStart.SameInput(_input, _definition.Input.Write(input)) || !SameFile(Call.File, file))
            throw new PortaqorException(ErrorCode.Conflict, $"{_definition.Label} runs already for this key of OneAtATime.");
        return this;
    }

    private static bool SameFile(PageFile? first, PageFile? next) => first is null ? next is null :
        next is not null && first.Name == next.Name && first.Content.AsSpan().SequenceEqual(next.Content);

    /// <summary>What the handler gets. Change it between two runs, for example to give a record to a job that a handler has started.</summary>
    public CallDouble Call { get; set; }

    /// <summary>The ID that the handler sees.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>The registered name. The work after the end of a job has the name of that job.</summary>
    public string Name => _definition.Name;

    /// <summary>When it was started.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Where it is now. After a failure that is repeated and during a delay it is <see cref="JobState.Queued"/>.</summary>
    public JobState State { get; private set; } = JobState.Queued;

    /// <summary>How many runs there were.</summary>
    public int Attempt { get; private set; }

    /// <summary>How many of them count as failed. A lost worker counts, a wait and an outage of another system do not.</summary>
    public int Failures { get; private set; }

    /// <summary>The input that it waits for. Null when it waits for none.</summary>
    public string? WaitsFor
    {
        get
        {
            lock (_lock) return State is JobState.Waiting ? _wait?.Input : null;
        }
    }

    /// <summary>When a delay is over, or when the deadline of a wait passes. Null when it waits for no time.</summary>
    public DateTimeOffset? WaitsUntil
    {
        get
        {
            lock (_lock) return _wait?.Until;
        }
    }

    /// <summary>The code of the end, such as <c>failed</c>, <c>input_deadline</c> or <c>worker_lost</c>. Null after a success.</summary>
    public string? Code { get; private set; }

    /// <summary>The <c>Reason</c> of the exception that ended it.</summary>
    public string? Reason { get; private set; }

    /// <summary>The exception of the latest run. Null when it succeeded or waits.</summary>
    public Exception? Error { get; private set; }

    /// <summary>The items that the handler has reported with <c>PartlySucceeded</c>.</summary>
    public IReadOnlyList<ItemFailure> ItemFailures { get; private set; } = [];

    /// <summary>
    /// What the handler has reported, the latest last. Each read gets a fresh copy. Data that can only be written is a <see cref="JsonElement"/>.
    /// </summary>
    public IReadOnlyList<JobProgress> Progress
    {
        get
        {
            StoredProgress[] reports;
            lock (_lock) reports = [.. _progress];
            return Array.ConvertAll(reports, report => report.Read());
        }
    }

    /// <summary>
    /// The names of the stored steps, in no order. <c>StartOnceAsync</c> and <c>PollAsync</c> also store marks, which end with <c>/started</c>, <c>/confirming</c> and
    /// <c>/since</c>.
    /// </summary>
    public IReadOnlyCollection<string> Steps
    {
        get
        {
            lock (_lock) return [.. _steps.Keys];
        }
    }

    /// <summary>
    /// The work after the end, with <c>OnEnded</c> or <c>NotifyStarter</c>. It is a job of its own, so run it with <see cref="RunAsync"/>. Null while the
    /// job has not ended or when nothing is registered.
    /// </summary>
    public JobDouble? EndWork { get; private set; }

    /// <summary>True when it will not run again.</summary>
    public bool HasEnded => State >= JobState.Succeeded;

    /// <summary>
    /// What a page gets as <c>can.cancel</c>, for somebody whom the rule lets cancel. False after a cancellation, after <c>DisallowCancelAsync</c> and at
    /// the end.
    /// </summary>
    public bool CanCancel
    {
        get
        {
            lock (_lock) return !HasEnded && !_cancelRequested && !_isTooLateToCancel;
        }
    }

    internal string? SingleKey { get; init; }

    /// <summary>From <c>Exclusive</c>. It has the lock from its start or from its first run until it has ended.</summary>
    internal string? LockKey { get; init; }

    internal bool HasFile { get; private set; }

    internal EngineDouble Engine => _engine;

    internal bool IsEndWork => _ends is not null;

    internal bool IsCancelRequested => _cancelRequested;

    /// <summary>The result, after it was JSON.</summary>
    /// <exception cref="PortaqorTestException">The job has not succeeded. The inner exception is the one of the handler.</exception>
    public TResult? Result<TResult>() => State is JobState.Succeeded or JobState.PartlySucceeded && _result is { } json
        ? JsonSerializer.Deserialize<TResult>(json, PortaqorJson.Plain)
        : throw new PortaqorTestException($"The job {Name} has no result, because it is {State}{(Code is null ? "" : $" with the code '{Code}'")}. {Error?.Message}", Error);

    /// <summary>The stored result of a finished step.</summary>
    public TResult? StepResult<TResult>(string name)
    {
        lock (_lock)
        {
            return _steps.TryGetValue(name, out var step) ? JsonSerializer.Deserialize<TResult>(step.Json, PortaqorJson.Plain)
                : throw new PortaqorTestException($"The step '{name}' of the job {Name} is not finished.");
        }
    }

    /// <summary>
    /// Loses the worker right after this step is stored, as when its process dies there. The run ends and counts as failed, and the next one goes on
    /// after the step. It happens once.
    /// </summary>
    public void LoseWorkerAfter(string step)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(step);
        lock (_lock) _loseAfter.Add(step);
    }

    /// <summary>Sends an answer. It is stored until the handler waits for it, and a waiting job can run again at once.</summary>
    /// <param name="input">Registered name of the input.</param>
    /// <param name="value">Of the registered type.</param>
    /// <param name="from">Who sends it. Default: who has started the job.</param>
    /// <exception cref="PortaqorException">The job has ended, or the answer comes after the deadline.</exception>
    public void Answer(string input, object value, Originator? from = null) => Add(input, Check(input, value), from ?? Call.Originator);

    /// <summary>Asks for the end of the job. It ends at once, or after the run that goes on now. After the end it does nothing.</summary>
    /// <exception cref="PortaqorException">The handler has called <c>DisallowCancelAsync</c>: a conflict with the reason <c>too_late</c>.</exception>
    public void Cancel()
    {
        MemoryRun? run;
        lock (_lock)
        {
            if (HasEnded) return;
            ThrowIfTooLateToCancel();
            _cancelRequested = true;
            run = _run;
        }

        if (run is null) End(JobState.Cancelled, null, null);
        else run.StopNow();
    }

    /// <summary>Runs the handler once, until it ends, waits or fails.</summary>
    /// <returns>The state after this run. <see cref="Error"/> has the exception of the handler, which is not thrown here.</returns>
    /// <exception cref="PortaqorTestException">The job has ended, runs already, or waits for something that has not happened: a time, an answer or a lock.</exception>
    public async Task<JobState> RunAsync(CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        MemoryRun run;
        lock (_lock)
        {
            if (HasEnded) throw new PortaqorTestException($"The job {Name} has ended as {State}.");
            if (_run is not null) throw new PortaqorTestException($"The job {Name} runs already.");
            if (_wait is { } wait)
            {
                throw new PortaqorTestException(wait.Input is null
                    ? $"The job {Name} goes on at {wait.Until:O}. Move the clock with Advance."
                    : $"The job {Name} waits for the input '{wait.Input}' until {wait.Until:O}. Send it with Answer, or move the clock with Advance.");
            }

            // As in the queue of the engine: no attempt, and its state stays.
            if (LockKey is { } key && !_engine.Locks.TryTake(key, Id))
                throw new PortaqorTestException($"The job {Name} waits for the lock '{_definition.Exclusive!.Name}' of Exclusive, held by {_engine.DescribeHolder(key)}. It can run when that has ended.");

            Attempt++;
            State = JobState.Running;
            Error = null;
            _run = run = new MemoryRun(this, new JobLease(Id, Attempt, Guid.NewGuid()), stop);
        }

        await using var scope = _engine.Scopes.CreateAsyncScope();
        Task<byte[]?> handler;
        try
        {
            handler = HandleAsync(run, scope.ServiceProvider, stop.Token);
            // The engine does not wait for a handler that has lost its job or waits, whatever it does with the exception.
            if (await Task.WhenAny(handler, run.Over) != handler)
            {
                await stop.CancelAsync();
                await ((Task)handler).WaitAsync(new EngineTimes().Grace, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            run.Close();
            lock (_lock) _run = null;
        }

        Finish(run, handler);
        if (handler.IsCanceled || handler.IsFaulted) cancellationToken.ThrowIfCancellationRequested();
        return State;
    }

    internal void ThrowIfTooLateToCancel()
    {
        lock (_lock)
        {
            if (!HasEnded && _isTooLateToCancel) throw new PortaqorException(ErrorCode.Conflict, $"Job {Id} cannot be cancelled any more.") { Reason = JobControl.TooLate };
        }
    }

    /// <returns>False when somebody has cancelled it before.</returns>
    internal bool CloseCancel()
    {
        lock (_lock) return _isTooLateToCancel = !_cancelRequested;
    }

    /// <summary>The deadline of its wait, or the end of its delay, when the clock has moved.</summary>
    internal void PassDeadline()
    {
        lock (_lock)
        {
            if (_wait is not { } wait || _engine.Now < wait.Until) return;
            _wait = null;
            if (wait.Input is null) return;
            if (wait.GoesOn)
            {
                // Stored, so that every later run takes the same way.
                _inputs.Add(new StoredInput(wait.Input, "null"u8.ToArray(), null) { UsedBy = wait.Name });
                State = JobState.Queued;
                return;
            }
        }

        End(JobState.Failed, "input_deadline", null);
    }

    /// <summary>The answer as it is stored, after the checks of the registration.</summary>
    internal byte[] Check(string input, object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (HasEnded) throw new PortaqorException(ErrorCode.Conflict, $"Job {Id} has ended.");
        if (IsEndWork || !_definition.Inputs.TryGetValue(input, out var registered)) throw PortaqorException.InvalidField("name", "This job has no such input.");
        if (registered.Input.Type != value.GetType()) throw new InvalidOperationException($"The input '{input}' of {Name} is registered as {registered.Input.Type.Name}.");
        using var scope = _engine.Scopes.CreateScope();
        registered.Input.Validate(value, scope.ServiceProvider);
        return registered.Input.Write(value);
    }

    /// <summary>A commit that touches several jobs takes these locks in order of ID.</summary>
    internal Lock RowLock => _lock;

    internal void CheckRoom(int count)
    {
        if (HasEnded) throw new PortaqorException(ErrorCode.Conflict, $"Job {Id} has ended.");
        if (_inputs.Count(stored => stored.UsedBy is null) + count > MostOpenInputs)
            throw new PortaqorException(ErrorCode.Limited, $"Job {Id} has room for only {MostOpenInputs} unread answers.");
    }

    internal void Add(string input, byte[] json, Originator from)
    {
        lock (_lock)
        {
            CheckRoom(1);
            _inputs.Add(new StoredInput(input, json, from));
            if (_wait?.Input != input) return;
            _wait = null;
            State = JobState.Queued;
        }
    }

    /// <summary>The answer for this wait: the one it got before, or the oldest that no other wait has.</summary>
    internal StoredInput? Take(string input, string wait)
    {
        lock (_lock)
        {
            var taken = _inputs.Find(stored => stored.UsedBy == wait) ?? _inputs.Find(stored => stored.Name == input && stored.UsedBy is null);
            taken?.UsedBy = wait;
            return taken;
        }
    }

    /// <summary>The run ends here. A cancellation that was asked for wins.</summary>
    internal void Suspend(string? input, string name, TimeSpan time, bool goesOn)
    {
        lock (_lock)
        {
            // A delay is over for every later run. It takes its place before it has passed, because nothing runs until then.
            if (input is null) _inputs.Add(new StoredInput("", "null"u8.ToArray(), null) { UsedBy = name });
            if (_cancelRequested) return;
            _wait = new Wait(input, name, _engine.Now + time, goesOn);
            if (input is not null && LockKey is { } key && _definition.ReleasesLockFor(input)) _engine.Locks.Free(key, Id);
        }
    }

    internal bool TryGetStep(string name, out byte[] json)
    {
        lock (_lock)
        {
            var isFound = _steps.TryGetValue(name, out var step);
            json = step.Json;
            return isFound;
        }
    }

    internal void Store(string name, byte[] json)
    {
        lock (_lock) _steps[name] = (json, _engine.Now);
    }

    internal void Forget(string name)
    {
        lock (_lock) _steps.Remove(name);
    }

    internal TimeSpan AgeOf(string name)
    {
        lock (_lock) return _engine.Now - _steps[name].At;
    }

    /// <summary>True once for each request of the test.</summary>
    internal bool IsLostAfter(string name)
    {
        lock (_lock) return _loseAfter.Remove(name);
    }

    internal void Report(JobProgress progress)
    {
        var data = ProgressReports.WriteData(progress, _definition.Progress);
        var type = _definition.Progress?.Type ?? progress.Data?.GetType();
        lock (_lock) _progress.Add(new StoredProgress(progress.Percent, ProgressReports.Step(progress.Step), type, data));
    }

    private sealed record StoredProgress(int Percent, string? Step, Type? Type, byte[]? Data)
    {
        public JobProgress Read()
        {
            if (Data is null) return new JobProgress(Percent, Step);
            try
            {
                return new JobProgress(Percent, Step, JsonSerializer.Deserialize(Data, Type!, PortaqorJson.Plain));
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
            {
                // A progress report is an output. The host need not supply a reader for it.
                return new JobProgress(Percent, Step, JsonSerializer.Deserialize<JsonElement>(Data));
            }
        }
    }

    internal void ReleaseFile() => HasFile = false;

    private async Task<byte[]?> HandleAsync(MemoryRun run, IServiceProvider services, CancellationToken cancellationToken)
    {
        // Not before the caller waits for this task, whatever the handler does first.
        await Task.Yield();
        if (_ends is { } ended)
        {
            var system = Call with { Originator = new Originator(OriginatorKind.System, null, "ended"), Roles = [], Information = new Dictionary<string, string>() };
            var after = _engine.Begin(null, system, services, run, CallKind.Ended, null, WorkNames.Ended(Name));
            run.Call = after;
            await RunEndWorkAsync(after, ended, services, cancellationToken);
            return null;
        }

        var input = _definition.ReadStored(_definition.Version, _input, services);
        var call = _engine.Begin(_definition, Call, services, run, CallKind.Job, input);
        run.Call = call;
        if (HasFile && Call.File is { } file) call.SetFile(new MemoryFile(file));
        return _definition.Result.Write(await _definition.Handler(ContextFactory.Create(call), input, cancellationToken));
    }

    private async Task RunEndWorkAsync(CallState call, JobDouble ended, IServiceProvider services, CancellationToken cancellationToken)
    {
        var outcome = Enum.Parse<JobEnd>(ended.State.ToString());
        if (_definition.NoticeFor(outcome) is { } notice && ended.Call.Originator is { Kind: OriginatorKind.Contact, ContactId: { } starter })
        {
            var state = JsonNamingPolicy.SnakeCaseLower.ConvertName(ended.State.ToString());
            var record = ended.Call.Record is { } row ? new RowReference(row.Table, row.Id) : (RowReference?)null;
            await call.Run.StepAsync(
                "portaqor/notice",
                async (_, token) =>
                {
                    await call.Live.SendToContactAsync(notice.MessageName, starter, notice.Create(ended.Id, Name, state, ended.Code, ended.Reason, record), token);
                    return None.Value;
                },
                cancellationToken);
        }

        if (_definition.HandlerFor(outcome) is not { } handler) return;
        Dictionary<string, byte[]?> steps;
        lock (ended._lock) steps = ended._steps.ToDictionary(step => step.Key, byte[]? (step) => step.Value.Json, StringComparer.Ordinal);
        var info = new EndedJobInfo(ended.Id, outcome, ended.Code, ended.Reason, ended.Call.Originator, steps);
        await handler(new EndedJobContext(call, info), _definition.ReadStored(_definition.Version, _input, services), cancellationToken);
    }

    /// <summary>What the end of a run means, as the engine decides it.</summary>
    private void Finish(MemoryRun run, Task<byte[]?> handler)
    {
        var error = handler.IsFaulted ? handler.Exception.InnerException : handler.IsCanceled ? new OperationCanceledException() : null;
        if (run.IsLost)
        {
            Error = error;
            Fail("worker_lost", null, cancelFirst: true);
        }
        else if (run.IsSuspended)
        {
            FinishWait();
        }
        else if (_cancelRequested) End(JobState.Cancelled, null, null);
        else if (error is null)
        {
            _result = handler.Result;
            ItemFailures = _definition.FailureDisclosure == FailureDisclosure.Full ? run.Failures : [];
            End(run.Failures.Count == 0 ? JobState.Succeeded : JobState.PartlySucceeded, null, null);
        }
        else FinishError(error);
    }

    private void FinishWait()
    {
        if (_cancelRequested) End(JobState.Cancelled, null, null);
        else lock (_lock) State = _wait?.Input is null ? JobState.Queued : JobState.Waiting;
    }

    private void FinishError(Exception error)
    {
        Error = error;
        var reason = PageFailure.Of(error, _definition.FailureDisclosure)?.Reason;
        switch (error)
        {
            case PermanentJobException permanent:
                End(JobState.Failed, permanent.Code ?? "failed", reason);
                break;
            case PortaqorException { Code: ErrorCode.Invalid }:
                End(JobState.Failed, "invalid", reason);
                break;
            case PortaqorException { Code: ErrorCode.Denied }:
                End(JobState.Denied, "denied", reason);
                break;
            case PortaqorException { Code: ErrorCode.Unavailable }:
                State = JobState.Queued;
                break;
            case PortaqorException known:
                Fail(ErrorCodes.Text(known.Code), reason);
                break;
            default:
                Fail("failed", reason);
                break;
        }
    }

    private void Fail(string code, string? reason, bool cancelFirst = false)
    {
        Failures++;
        var isLast = Failures >= (IsEndWork ? _definition.EndAttempts ?? DefaultEndAttempts : _definition.MaxFailures);
        if (_cancelRequested && (cancelFirst || !isLast)) End(JobState.Cancelled, code, null);
        else if (isLast) End(JobState.Failed, code, reason);
        else (State, Code) = (JobState.Queued, code);
    }

    private void End(JobState state, string? code, string? reason)
    {
        lock (_lock)
        {
            if (HasEnded) return;
            (State, Code, Reason, _wait, HasFile) = (state, code, reason, null, false);
            if (IsEndWork || !_definition.HasEndWork)
            {
                if (LockKey is { } held) _engine.Locks.Free(held, Id);
                return;
            }

            var protect = LockKey is not null && _definition.LocksCleanup(Enum.Parse<JobEnd>(state.ToString()));
            EndWork = new JobDouble(_engine, _definition, _input, Call, ends: this) { LockKey = protect ? LockKey : null };
            // Transfer without a gap. If somebody else took it during a released wait, cleanup must queue behind that work.
            if (EndWork.LockKey is { } key) _engine.Locks.TryTake(key, EndWork.Id, Id);
            else if (LockKey is { } release) _engine.Locks.Free(release, Id);
        }

        _engine.Add(EndWork);
    }

    /// <param name="Input">Null for a delay.</param>
    /// <param name="Name">Of the wait.</param>
    /// <param name="Until">The deadline.</param>
    /// <param name="GoesOn">Without an answer after the deadline.</param>
    private sealed record Wait(string? Input, string Name, DateTimeOffset Until, bool GoesOn);

    /// <param name="Name">Of the input. Empty for a delay.</param>
    /// <param name="Json">As it is stored.</param>
    /// <param name="From">Null: the deadline has passed.</param>
    internal sealed record StoredInput(string Name, byte[] Json, Originator? From)
    {
        public string? UsedBy { get; set; }
    }
}
