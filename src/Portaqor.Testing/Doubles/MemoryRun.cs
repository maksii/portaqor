using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>
/// One run of a job in memory, with the rules of <see cref="JobRun"/>. A test compares the two with the same handler, so change them together.
/// </summary>
internal sealed class MemoryRun(JobDouble job, JobLease lease, CancellationTokenSource stop) : IJobRun
{
    private const int LongestName = 200;
    private const int LargestResult = 64 * 1024;

    private static readonly EngineTimes Times = new();

    private readonly Lock _lock = new();
    private readonly AsyncLocal<bool> _inStep = new();
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _waits = new(StringComparer.Ordinal);
    private readonly List<ItemFailure> _failures = [];
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CallState? _call;
    private string? _part;

    public JobLease Lease { get; } = lease;

    public DateTimeOffset CreatedAt => job.CreatedAt;

    public JobStop Stop => job.IsCancelRequested ? JobStop.Cancelled : IsSuspended ? JobStop.GoesOn : IsLost ? JobStop.GoesOn : JobStop.None;

    public CallState Call
    {
        private get => _call ?? throw new InvalidOperationException("The run has no call yet.");
        set => _call = value;
    }

    /// <summary>Completes when the job waits or its worker is lost.</summary>
    public Task Over => _over.Task;

    public bool IsLost { get; private set; }

    public bool IsSuspended { get; private set; }

    public IReadOnlyList<ItemFailure> Failures
    {
        get
        {
            lock (_lock) return [.. _failures];
        }
    }

    /// <summary>For a cancellation.</summary>
    public void StopNow() => stop.Cancel();

    /// <summary>A handler that goes on after its run changes nothing.</summary>
    public void Close() => _call?.Gate.Close(new JobLostException());

    public void BeginPart(string key) => _part = key;

    public Guid StepId(string name)
    {
        var id = SHA256.HashData(Encoding.UTF8.GetBytes($"{Lease.JobId:D}/{FullName(name)}")).AsSpan(0, 16);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }

    public Task<TValue> StepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var fullName = FullName(name);
        return OnceAsync(name, [fullName], fullName, () => RunStepAsync(fullName, run, cancellationToken), cancellationToken);
    }

    public Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<(bool IsFound, TValue Value)>> confirm,
        Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(confirmFor, TimeSpan.Zero);
        if (_inStep.Value) throw new InvalidOperationException("Start work outside a step. StartOnceAsync is a step itself.");
        var fullName = FullName(name);
        var mark = JobRun.StartedMark(fullName);
        var clock = JobRun.ConfirmingMark(fullName);
        return OnceAsync(name, [fullName, mark, clock], fullName, async () =>
        {
            Exception? failure = null;
            if (!job.TryGetStep(mark, out _) && !job.TryGetStep(clock, out _))
            {
                // From here on the work may exist, whatever happens to the run.
                job.Store(mark, "true"u8.ToArray());
                var watch = new EffectWatch();
                try
                {
                    return await RunStepAsync(
                        fullName,
                        async (step, token) =>
                        {
                            try
                            {
                                return await Call.Effects.WatchAsync(watch, () => start(step, token));
                            }
                            catch (Exception exception)
                            {
                                failure = exception;
                                throw;
                            }
                        },
                        cancellationToken);
                }
                catch (Exception exception) when (ReferenceEquals(exception, failure))
                {
                    if (watch.ProvesNothingHappened(exception))
                    {
                        job.Forget(mark);
                        throw;
                    }

                    if (cancellationToken.IsCancellationRequested || Call.Gate.IsClosed || exception is PermanentJobException or PortaqorException { Code: ErrorCode.Denied or ErrorCode.Invalid }) throw;
                }
            }

            if (!job.TryGetStep(clock, out _)) job.Store(clock, "true"u8.ToArray());
            var context = new StepContext($"{Lease.JobId:D}/{fullName}");
            var (isFound, value) = await AskAsync(clock, token => confirm(context, token), every, confirmFor, passOutages: true, cancellationToken);
            if (!isFound)
                throw new PermanentJobException($"The step '{name}' was started, and it is not known whether the other system has done it.", failure) { Code = ErrorCodes.Text(ErrorCode.OutcomeUnknown) };
            return await RunStepAsync(fullName, (_, _) => Task.FromResult(value), cancellationToken);
        }, cancellationToken);
    }

    public Task<TValue> PollAsync<TValue>(
        string name, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> probe, Backoff every, TimeSpan deadline, TValue none, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(every);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        CheckWait(deadline);
        var fullName = FullName(name);
        var mark = $"{fullName}/since";
        return OnceAsync(name, [fullName, mark], fullName, async () =>
        {
            if (!job.TryGetStep(mark, out _)) job.Store(mark, "true"u8.ToArray());
            var (isFound, value) = await AskAsync(mark, probe, every, deadline, passOutages: false, cancellationToken);
            return await RunStepAsync(fullName, (_, _) => Task.FromResult(isFound ? value : none), cancellationToken);
        }, cancellationToken);
    }

    public async Task DisallowCancelAsync(CancellationToken cancellationToken)
    {
        await Call.Gate.PassAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // At once, also in a step that fails later.
        if (!job.CloseCancel()) throw new OperationCanceledException("The job was cancelled before.");
    }

    public async Task ReleaseFileAsync(CancellationToken cancellationToken)
    {
        if (Call.Definition is not JobDefinition { File: not null }) throw new InvalidOperationException($"{Call.Name} does not register AcceptsFile.");
        await Call.Gate.PassAsync(cancellationToken);
        job.Engine.Stage.Add(() =>
        {
            job.ReleaseFile();
            Call.SetFile(null);
        });
    }

    public async Task ReportAsync(JobProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await Call.Gate.PassAsync(cancellationToken);
        job.Report(progress);
    }

    public async Task<JobInput<TValue>> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class =>
        await WaitForAsync<TValue>(input, deadline, key, goesOn: false, cancellationToken) ?? throw new PermanentJobException($"The deadline of the input '{input}' has passed.");

    public Task<JobInput<TValue>?> TryWaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class =>
        WaitForAsync<TValue>(input, deadline, key, goesOn: true, cancellationToken);

    public async Task DelayAsync(TimeSpan delay, string? key, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);
        var wait = await BeginWaitAsync("", key, delay, cancellationToken);
        if (job.Take("", wait) is null) Suspend(null, wait, delay, goesOn: true);
    }

    public void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        Call.Gate.ThrowIfClosed();
        lock (_lock) _failures.AddRange(failures);
    }

    private async Task<JobInput<TValue>?> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, bool goesOn, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        if (Call.Definition is not JobDefinition definition || !definition.Inputs.TryGetValue(input, out var registered))
            throw new InvalidOperationException($"{Call.Name} registers no input '{input}'.");
        if (registered.Input.Type != typeof(TValue)) throw new InvalidOperationException($"The input '{input}' of {Call.Name} is registered as {registered.Input.Type.Name}.");
        var wait = await BeginWaitAsync(input, key, deadline, cancellationToken);
        if (job.Take(input, wait) is not { } received)
        {
            Suspend(input, wait, deadline, goesOn);
            return null;
        }

        if (received.From is null) return null;
        var answer = (TValue)registered.Input.ReadLenient(received.Json, Call.Services);
        Call.Answers.Enqueue(answer);
        return new JobInput<TValue>(answer, received.From);
    }

    private async Task<string> BeginWaitAsync(string input, string? key, TimeSpan time, CancellationToken cancellationToken)
    {
        CheckWait(time);
        if (key is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            if (key.Length > LongestName || key.Any(char.IsControl)) throw new ArgumentException($"The key of a wait has at most {LongestName} characters and no control characters.", nameof(key));
        }

        await Call.Gate.PassAsync(cancellationToken);
        if (key is not null) return $"{input}@{key}";
        lock (_lock) return $"{input}#{_waits[input] = _waits.GetValueOrDefault(input) + 1}";
    }

    private void CheckWait(TimeSpan time)
    {
        if (_inStep.Value) throw new InvalidOperationException("Wait outside a step.");
        var kept = job.Engine.Settings.Retention.TemporaryFiles;
        if (job.HasFile && time > kept)
            throw new InvalidOperationException($"{Call.Name} has a file, which is kept for {kept}. It cannot wait for {time}. Call ReleaseFileAsync when the file is not needed any more.");
    }

    /// <summary>Ends the run. The exception must pass, and nothing of the call works any more when the handler catches it.</summary>
    private void Suspend(string? input, string wait, TimeSpan time, bool goesOn)
    {
        job.Suspend(input, wait, time, goesOn);
        IsSuspended = true;
        Call.Gate.Suspend();
        _over.TrySetResult();
        Call.Gate.ThrowIfClosed();
    }

    private string FullName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > LongestName || name.Any(char.IsControl)) throw new ArgumentException($"The name of a step has at most {LongestName} characters and no control characters.", nameof(name));
        return _part is { } part ? $"{part}/{name}" : name;
    }

    private async Task<TValue> OnceAsync<TValue>(string name, string[] names, string fullName, Func<Task<TValue>> run, CancellationToken cancellationToken)
    {
        await Call.Gate.PassAsync(cancellationToken);
        lock (_lock)
        {
            if (names.Any(_used.Contains)) throw new InvalidOperationException($"The step '{name}' was used twice. Include a number in a loop.");
            _used.UnionWith(names);
        }

        try
        {
            return job.TryGetStep(fullName, out var stored) ? JsonSerializer.Deserialize<TValue>(stored, PortaqorJson.Plain)! : await run();
        }
        catch
        {
            // The handler may catch the error and try the step again.
            lock (_lock) _used.ExceptWith(names);
            throw;
        }
    }

    private async Task<TValue> RunStepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken)
    {
        var work = new MemoryWork();
        var value = await job.Engine.Stage.CollectAsync(work, () =>
        {
            _inStep.Value = true;
            return run(new StepContext($"{Lease.JobId:D}/{name}"), cancellationToken);
        });
        Call.Gate.ThrowIfClosed();
        var (json, copy) = Copy(name, value);
        if (json.Length > LargestResult) throw new InvalidOperationException($"The result of the step '{name}' has {json.Length} bytes. At most {LargestResult} are stored: return IDs and counts.");
        work.Apply();
        job.Store(name, json);
        if (job.IsLostAfter(name))
        {
            IsLost = true;
            Call.Gate.Close(new JobLostException());
            _over.TrySetResult();
            Call.Gate.ThrowIfClosed();
        }

        return copy;
    }

    /// <summary>
    /// The engine returns the object itself in the run that makes it, and what the JSON says in every later one. The double returns the second at once, so a
    /// result that loses something is noticed without another run.
    /// </summary>
    private static (byte[] Json, TValue Copy) Copy<TValue>(string name, TValue value)
    {
        try
        {
            var json = NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(value, PortaqorJson.Plain));
            return (json, JsonSerializer.Deserialize<TValue>(json, PortaqorJson.Plain)!);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new InvalidOperationException($"The result of the step '{name}' cannot be stored as JSON and read again: {exception.Message}", exception);
        }
    }

    private async Task<(bool IsFound, TValue Value)> AskAsync<TValue>(
        string mark, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> ask, Backoff every, TimeSpan limit, bool passOutages, CancellationToken cancellationToken)
    {
        var before = job.AgeOf(mark);
        var began = job.Engine.Now;
        while (true)
        {
            await Call.Gate.PassAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var isLast = before + (job.Engine.Now - began) >= limit;
            try
            {
                var answer = await ask(cancellationToken);
                Call.Gate.ThrowIfClosed();
                if (answer.IsFound) return answer;
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable && !passOutages && !Call.Gate.IsClosed)
            {
                // No answer yet.
            }

            if (isLast) return default;
            var here = job.Engine.Now - began;
            var pause = every.After(before + here, limit - before - here);
            if (Call.Kind is CallKind.Job && (pause >= Times.LongPause || here + pause > Times.PollInPlace) && pause > TimeSpan.Zero)
                Suspend(null, string.Create(CultureInfo.InvariantCulture, $"~{mark}/{Lease.Attempt}"), pause, goesOn: true);
            // The engine waits here without giving the job away. The clock of the double does it at once.
            job.Engine.Advance(pause);
        }
    }
}
