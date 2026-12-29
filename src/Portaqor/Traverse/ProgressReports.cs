using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Stores the newest progress of an attempt at most once a second. The last value goes with the statements that end the attempt.</summary>
internal sealed partial class ProgressReports(EngineServices services, CallState call, JobLease lease)
{
    private const int LargestData = 4 * 1024;
    private const int LongestStep = 500;

    private readonly Lock _lock = new();
    private readonly Bell _end = new(services.Time);
    private NpgsqlParameter[]? _newest;
    private Task _storing = Task.CompletedTask;
    private bool _ended;

    /// <summary>The worker and the test double check the same data.</summary>
    internal static byte[]? WriteData(JobProgress progress, OutputContract? contract)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(progress.Percent, nameof(progress));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(progress.Percent, 100, nameof(progress));
        if (progress.Data is not { } value) return null;
        if (contract is not null && !contract.Type.IsInstanceOfType(value))
            throw new InvalidOperationException($"The progress data must be of type {contract.Type.Name}.");
        var data = contract?.Write(value) ?? NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), PortaqorJson.Plain));
        if (data.Length > LargestData) throw new InvalidOperationException($"The progress data has {data.Length} bytes. At most {LargestData} are allowed.");
        return data;
    }

    internal static string? Step(string? text)
    {
        var step = text?.Replace('\0', '\uFFFD');
        return step?.Length > LongestStep ? step[..(char.IsHighSurrogate(step[LongestStep - 1]) ? LongestStep - 1 : LongestStep)] : step;
    }

    /// <summary>Returns at once: a handler does not wait for PostgreSQL to show how far it is.</summary>
    public void Report(JobProgress progress)
    {
        var data = WriteData(progress, (call.Definition as JobDefinition)?.Progress);
        var step = Step(progress.Step);
        NpgsqlParameter[] parameters = [DbValue.Of(lease.JobId), DbValue.Of(progress.Percent), DbValue.Of(step), DbValue.Json(data)];
        lock (_lock)
        {
            if (_ended) return;
            _newest = parameters;
            if (_storing.IsCompleted) _storing = StoreAsync();
        }
    }

    /// <summary>Waits for a value that is being stored. Later ones are only kept for <see cref="AddLast"/>.</summary>
    public async Task EndAsync()
    {
        Task storing;
        lock (_lock) (_ended, storing) = (true, _storing);
        _end.Ring();
        await storing;
    }

    /// <summary>Adds the value that was not stored yet. It stays until something stores it, because a unit of work can fail.</summary>
    public void AddLast(UnitOfWork work)
    {
        NpgsqlParameter[]? newest;
        lock (_lock) newest = _newest;
        if (newest is null) return;
        work.Add(WorkPhase.Write, JobSql.Progress, newest);
        work.OnCommitted(() => Stored(newest));
    }

    /// <summary>Percent, step and data for a wait. An early input keeps the attempt running, so leave the report pending.</summary>
    public NpgsqlParameter[] ForWait()
    {
        lock (_lock) return _newest?[1..] ?? [];
    }

    /// <summary>For an end that must be stored without anything from the handler.</summary>
    public void Forget()
    {
        lock (_lock) _newest = null;
    }

    private void Stored(NpgsqlParameter[] parameters)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_newest, parameters)) _newest = null;
        }
    }

    private async Task StoreAsync()
    {
        await Task.Yield();
        while (true)
        {
            try
            {
                var work = services.Units.Begin(lease);
                AddLast(work);
                // Sent again after a lost answer, it only stores the same values once more.
                work.VerifyWith(static (_, _) => Task.FromResult(false));
                work.Ring(Hints.Event);
                // Not the token of the handler: a value on its way is stored also when the handler ends.
                using var limit = new CancellationTokenSource(services.Times.QueryLimit);
                await call.CommitAsync(work, limit.Token);
            }
            catch (JobLostException)
            {
                // The gate of the call is closed now, and the engine learns it with the next renewal.
                return;
            }
            catch (Exception exception)
            {
                LogFailed(services.Logger, lease.JobId, services.Redactor.Describe(exception));
            }

            await _end.WaitAsync(services.Times.ReportEvery, CancellationToken.None);
            lock (_lock)
            {
                if (_newest is not null && !_ended) continue;
                // Under the lock, so that a report from now on starts anew.
                _storing = Task.CompletedTask;
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The progress of job {JobId} could not be stored. The next value follows: {Error}")]
    private static partial void LogFailed(ILogger logger, Guid jobId, string error);
}
