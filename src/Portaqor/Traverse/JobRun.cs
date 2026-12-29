using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <inheritdoc cref="IJobRun"/>
internal sealed partial class JobRun(EngineServices services, JobLease lease, Func<JobStop> stop) : IJobRun
{
    private const int LongestName = 200;
    private const int LargestResult = 64 * 1024;

    private readonly Lock _lock = new();
    private readonly AsyncLocal<bool> _inStep = new();
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _waits = new(StringComparer.Ordinal);
    private readonly List<ItemFailure> _failures = [];
    private readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _committingWaits;
    private TaskCompletionSource? _waitsDone;
    private CallState? _call;
    private ProgressReports? _reports;
    private Task<Dictionary<string, byte[]?>>? _finished;
    private string? _part;

    public JobLease Lease { get; } = lease;

    public required DateTimeOffset CreatedAt { get; init; }

    public JobStop Stop => stop();

    /// <summary>Tells the attempt that the database has a cancellation.</summary>
    public required Action Cancelled { get; init; }

    /// <summary>Set once by the engine, because the call and its run need each other.</summary>
    public CallState Call
    {
        private get => _call ?? throw new InvalidOperationException("The run has no call yet.");
        set
        {
            _call = value;
            _reports = new ProgressReports(services, value, Lease);
        }
    }

    /// <summary>The temporary file of the job. Null when it has none, or has released it.</summary>
    public Guid? FileId { get; set; }

    public ProgressReports Reports => _reports!;

    /// <summary>Ends when the job waits. The attempt is then over, whatever the handler does.</summary>
    public Task Suspended => _suspended.Task;

    /// <summary>Waits already sent to PostgreSQL can still explain a missing lease.</summary>
    public Task PendingWaits
    {
        get
        {
            lock (_lock)
            {
                if (_committingWaits == 0) return Task.CompletedTask;
                _waitsDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _waitsDone.Task;
            }
        }
    }

    /// <summary>The attempt that would have waited ended the job instead, because its cancellation was requested.</summary>
    public bool EndedCancelled { get; private set; }

    public bool HasItemFailures
    {
        get
        {
            lock (_lock) return _failures.Count != 0;
        }
    }

    /// <summary>Items that failed, as JSON, or null when there are none.</summary>
    public byte[]? ItemFailures
    {
        get
        {
            lock (_lock) return _failures.Count == 0 ? null : NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(_failures, PortaqorJson.Plain));
        }
    }

    public void BeginPart(string key) => _part = key;

    public Guid StepId(string name)
    {
        // Version 8: made by a rule of the application.
        var id = SHA256.HashData(Encoding.UTF8.GetBytes($"{Lease.JobId:D}/{FullName(name)}")).AsSpan(0, 16);
        id[6] = (byte)((id[6] & 0x0F) | 0x80);
        id[8] = (byte)((id[8] & 0x3F) | 0x80);
        return new Guid(id, bigEndian: true);
    }

    private string FullName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > LongestName || name.Any(char.IsControl)) throw new ArgumentException($"The name of a step has at most {LongestName} characters and no control characters.", nameof(name));
        return _part is { } part ? $"{part}/{name}" : name;
    }

    public async Task<TValue> StepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var fullName = FullName(name);
        await Call.Gate.PassAsync(cancellationToken);
        lock (_lock)
        {
            // Two steps with one name would share one result, and the second would never run.
            if (!_used.Add(fullName)) throw new InvalidOperationException($"The step '{name}' was used twice. Include a number in a loop.");
        }

        try
        {
            if ((await LoadStepsAsync(cancellationToken)).TryGetValue(fullName, out var stored))
            {
                if (Call.IsDetailed) LogStep(Call.Logger, fullName, "is finished already", 0);
                return JsonSerializer.Deserialize<TValue>(stored ?? "null"u8, PortaqorJson.Plain)!;
            }

            return await RunStepAsync(fullName, run, cancellationToken);
        }
        catch
        {
            // The handler may catch the error and try the step again.
            lock (_lock) _used.Remove(fullName);
            throw;
        }
    }

    public async Task DisallowCancelAsync(CancellationToken cancellationToken)
    {
        await Call.Gate.PassAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var isClosed = false;
        // At once, also in a step: what comes next in it cannot be undone.
        var work = services.Units.Begin(Lease);
        work.Add(WorkPhase.Write, JobSql.CloseCancel, [DbValue.Of(Lease.JobId)], async (reader, token) => isClosed = await reader.ReadAsync(token) && reader.GetBoolean(0));
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        work.Ring(Hints.Event);
        await Call.CommitFinalAsync(work);
        if (isClosed) return;
        Cancelled();
        throw new OperationCanceledException("The job was cancelled before.");
    }

    public async Task ReleaseFileAsync(CancellationToken cancellationToken)
    {
        if (Call.Definition is not JobDefinition { File: not null }) throw new InvalidOperationException($"{Call.Name} does not register AcceptsFile.");
        await Call.Gate.PassAsync(cancellationToken);
        if (FileId is not { } file) return;
        // The sweep of the files deletes the content.
        await Call.SaveAsync("release of a file", work =>
        {
            work.Add(WorkPhase.Write, JobSql.ReleaseFile, [DbValue.Of(Lease.JobId), DbValue.Of(file)]);
            work.OnCommitted(() =>
            {
                FileId = null;
                Call.SetFile(null);
            });
        }, cancellationToken);
    }

    public async Task ReportAsync(JobProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await Call.Gate.PassAsync(cancellationToken);
        Reports.Report(progress);
    }

    public async Task<JobInput<TValue>> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class =>
        // Null only when an older version of the handler went on without an answer here.
        await WaitForAsync<TValue>(input, deadline, key, goesOn: false, cancellationToken) ?? throw new PermanentJobException($"The deadline of the input '{input}' has passed.");

    public Task<JobInput<TValue>?> TryWaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class =>
        WaitForAsync<TValue>(input, deadline, key, goesOn: true, cancellationToken);

    private async Task<JobInput<TValue>?> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, bool goesOn, CancellationToken cancellationToken) where TValue : class
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        if (Call.Definition is not JobDefinition definition || !definition.Inputs.TryGetValue(input, out var registered))
            throw new InvalidOperationException($"{Call.Name} registers no input '{input}'.");
        if (registered.Input.Type != typeof(TValue)) throw new InvalidOperationException($"The input '{input}' of {Call.Name} is registered as {registered.Input.Type.Name}.");
        var wait = await BeginWaitAsync(input, key, deadline, cancellationToken);

        (byte[] Value, Originator? From)? received = null;
        var work = services.Units.Begin(Lease);
        var releaseLock = definition.ReleasesLockFor(input);
        if (releaseLock) work.Ring(Hints.Job);
        work.Add(WorkPhase.Write, JobSql.WaitTake, [DbValue.Of(Lease.JobId), DbValue.Of(input), DbValue.Of(wait)]);
        work.Add(WorkPhase.Write, JobSql.WaitRead, [DbValue.Of(Lease.JobId), DbValue.Of(wait)], async (reader, token) =>
            received = await reader.ReadAsync(token) ? (reader.GetFieldValue<byte[]>(0), ReadSender((NpgsqlDataReader)reader)) : null);
        await ReleaseAsync(
            work, JobSql.Wait, JobSql.WaitWithProgress,
            [DbValue.Of(Lease.JobId), DbValue.Of(input), DbValue.Of(wait), DbValue.Of(deadline), DbValue.Of((int)Call.Timings.Elapsed.TotalMilliseconds), DbValue.Of(goesOn),
                DbValue.Of(releaseLock)]);

        var (value, from) = received ?? throw new InvalidOperationException("PostgreSQL gave neither an input nor a wait.");
        if (from is null) return null;
        var answer = (TValue)registered.Input.ReadLenient(value, Call.Services);
        Call.Answers.Enqueue(answer);
        return new JobInput<TValue>(answer, from);
    }

    public async Task DelayAsync(TimeSpan delay, string? key, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(delay, TimeSpan.Zero);
        // No input has an empty name.
        await PauseAsync(await BeginWaitAsync("", key, delay, cancellationToken), delay);
    }

    /// <summary>Queues the job for later, unless this pause is over.</summary>
    private async Task PauseAsync(string wait, TimeSpan delay)
    {
        await ReleaseAsync(
            services.Units.Begin(Lease), JobSql.Delay, JobSql.DelayWithProgress,
            [DbValue.Of(Lease.JobId), DbValue.Of(wait), DbValue.Of(delay), DbValue.Of((int)Call.Timings.Elapsed.TotalMilliseconds)]);
    }

    /// <summary>
    /// Returns the name of the wait, such as <c>approval#2</c> for the second one without a key, or <c>approval@phase-2</c>. It is the same in every attempt.
    /// </summary>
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
        // The step would be forgotten, and everything in it would run again after the wait.
        if (_inStep.Value) throw new InvalidOperationException("Wait outside a step.");
        if (FileId is not null && time > services.Settings.Retention.TemporaryFiles)
            throw new InvalidOperationException($"{Call.Name} has a file, which is kept for {services.Settings.Retention.TemporaryFiles}. It cannot wait for {time}. Call ReleaseFileAsync when the file is not needed any more.");
    }

    /// <summary>Adds the statement that releases the job, unless the wait is over, and stops the handler when it did.</summary>
    private async Task ReleaseAsync(UnitOfWork work, string sql, string sqlWithProgress, NpgsqlParameter[] parameters)
    {
        string? released = null;
        var progress = Reports.ForWait();
        work.Add(
            WorkPhase.Write, progress.Length == 0 ? sql : sqlWithProgress, [.. parameters, .. progress],
            async (reader, token) => released = await reader.ReadAsync(token) ? reader.GetString(1) : null);
        work.VerifyWith(async (connection, token) =>
        {
            // The job may already have resumed or been cancelled by a page. Only this worker's wait counts.
            released = await ReadWaitAsync(connection, token);
            return released is not null;
        });
        work.Ring(Hints.Event);
        lock (_lock) _committingWaits++;
        try
        {
            await Call.CommitFinalAsync(work);
            if (released is not null)
            {
                EndedCancelled = released == "cancelled";
                Call.Gate.Suspend();
                _suspended.TrySetResult();
            }
            Call.Gate.ThrowIfClosed();
        }
        finally
        {
            lock (_lock)
            {
                if (--_committingWaits == 0)
                {
                    _waitsDone?.TrySetResult();
                    _waitsDone = null;
                }
            }
        }
    }

    private async Task<string?> ReadWaitAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        // A page cancellation has no duration. A sweep writes worker_lost. Neither proves that the wait was committed.
        await using var command = new NpgsqlCommand(
            """
            SELECT kind FROM portaqor.job_timeline
             WHERE job_id = $1 AND attempt = $2 AND kind IN ('waiting', 'delayed', 'cancelled') AND duration_ms IS NOT NULL
               AND (kind = 'delayed' AND detail->>'worker' = $3::uuid::text
                    OR EXISTS (SELECT 1 FROM portaqor.job_timeline
                                WHERE job_id = $1 AND attempt = $2 AND kind = 'started' AND detail->>'worker' = $3::uuid::text))
             ORDER BY seq LIMIT 1
            """, connection)
        {
            Parameters = { DbValue.Of(Lease.JobId), DbValue.Of(Lease.Attempt), DbValue.Of(Lease.InstanceId) },
        };
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);
        Call.Gate.ThrowIfClosed();
        lock (_lock) _failures.AddRange(failures);
    }

    /// <summary>Null when nobody sent anything before the deadline.</summary>
    private static Originator? ReadSender(NpgsqlDataReader reader) => reader.GetString(1) switch
    {
        "deadline" => null,
        // The data of the contact who sent it was erased meanwhile. It was a contact, and nobody knows which one.
        "erased" => new Originator(OriginatorKind.Contact),
        _ => StoredJob.ReadOriginator(reader, 1),
    };

    private async Task<TValue> RunStepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken)
    {
        var startedAt = services.Time.GetTimestamp();
        var work = services.Units.Begin(Lease);
        var value = await Call.InUnitOfWorkAsync(work, () =>
        {
            // Set inside an async method of the call, so it ends together with the unit of work.
            _inStep.Value = true;
            return run(new StepContext($"{Lease.JobId:D}/{name}"), cancellationToken);
        });
        // Code that caught the exception of a closed gate must not have its step stored.
        Call.Gate.ThrowIfClosed();
        var result = NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(value, PortaqorJson.Plain));
        if (result.Length > LargestResult) throw new InvalidOperationException($"The result of the step '{name}' has {result.Length} bytes. At most {LargestResult} are stored: return IDs and counts.");
        var duration = (int)services.Time.GetElapsedTime(startedAt).TotalMilliseconds;
        work.Add(WorkPhase.Write, JobSql.StepSave,
            [DbValue.Of(Lease.JobId), DbValue.Of(name), DbValue.Of(Lease.Attempt), DbValue.Json(result), DbValue.Of(duration)]);
        work.VerifyWith(async (connection, token) =>
        {
            await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.job_step WHERE job_id = $1 AND name = $2 AND attempt = $3)", connection)
            {
                Parameters = { DbValue.Of(Lease.JobId), DbValue.Of(name), DbValue.Of(Lease.Attempt) },
            };
            return (bool)(await command.ExecuteScalarAsync(token))!;
        });
        await Call.CommitFinalAsync(work);
        if (Call.IsDetailed) LogStep(Call.Logger, name, "is finished", duration);
        if (services.Times.StepStored is { } stored)
        {
            await stored(Lease, name);
            Call.Gate.ThrowIfClosed();
        }

        return value;
    }

    /// <summary>Results of the attempts before, read once.</summary>
    private async Task<Dictionary<string, byte[]?>> LoadStepsAsync(CancellationToken cancellationToken)
    {
        // The first attempt has none, and most jobs have only one.
        if (Lease.Attempt == 1) return [];
        Task<Dictionary<string, byte[]?>> loading;
        lock (_lock)
        {
            if (_finished is null or { IsFaulted: true } or { IsCanceled: true }) _finished = LoadAsync();
            loading = _finished;
        }

        return await loading.WaitAsync(cancellationToken);

        async Task<Dictionary<string, byte[]?>> LoadAsync()
        {
            using var measurement = Call.Timings.Measure(CallPart.Database);
            using var limit = new CancellationTokenSource(services.Times.QueryLimit);
            var steps = await services.Database.QueryAsync(
                "SELECT name, result FROM portaqor.job_step WHERE job_id = $1", [DbValue.Of(Lease.JobId)],
                reader => (Name: reader.GetString(0), Result: reader.Get<byte[]>(1)), limit.Token);
            return steps.ToDictionary(step => step.Name, step => step.Result, StringComparer.Ordinal);
        }
    }

    // Keep these methods in one file. The logging generator can emit partial declarations in a different order between builds.
    [LoggerMessage(Level = LogLevel.Information, Message = "The step {Step} {What} after {DurationMs} ms.")]
    private static partial void LogStep(ILogger logger, string step, string what, int durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The step {Step} of job {JobId} may have started work in another system. It is now confirmed: {Reason}")]
    private static partial void LogStartUnclear(ILogger logger, string step, Guid jobId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The question {Step} of job {JobId} got no answer: {Reason}")]
    private static partial void LogNoAnswer(ILogger logger, string step, Guid jobId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The mark {Step} of job {JobId} could not be removed. The next attempt only confirms: {Reason}")]
    private static partial void LogMarkStays(ILogger logger, string step, Guid jobId, string reason);
}

/// <summary>Whether a lease still holds, read after a lost answer.</summary>
internal static class OwnedJob
{
    /// <summary>
    /// True when the job is no longer in this attempt. Either the unit of work was stored that gave it up, or a sweep was faster; the worker
    /// stops in both cases.
    /// </summary>
    public static async Task<bool> IsReleasedAsync(NpgsqlConnection connection, JobLease lease, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT NOT EXISTS (SELECT 1 FROM portaqor.job WHERE id = $1 AND attempt = $2 AND worker_id = $3 AND state = 'running')", connection)
        {
            Parameters = { DbValue.Of(lease.JobId), DbValue.Of(lease.Attempt), DbValue.Of(lease.InstanceId) },
        };
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
