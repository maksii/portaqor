using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>Proof that this instance owns one attempt of a job.</summary>
internal readonly record struct JobLease(Guid JobId, int Attempt, Guid InstanceId);

/// <summary>
/// The order of statements in one unit of work. Everybody takes locks in this order, so two units of work cannot wait for each
/// other.
/// </summary>
internal enum WorkPhase
{
    /// <summary>Locks and checks a job row that is not the own one, for example for an input.</summary>
    JobRow,

    /// <summary>Claims or finishes a request key.</summary>
    RequestKey,

    /// <summary>Takes an advisory lock and counts.</summary>
    Limit,

    /// <summary>Everything else.</summary>
    Write,
}

/// <summary>
/// Statements that are stored together or not at all. They leave as one batch without an explicit transaction: PostgreSQL runs it as
/// one transaction in one round trip, each statement sees a fresh snapshot, and a client that dies cannot leave a transaction open.
/// </summary>
/// <remarks>
/// Made by <see cref="WorkUnits"/>. Adding is safe from several threads. It is committed once; afterwards adding throws. A unit of
/// work that is never committed has no effect and needs no disposal.
/// </remarks>
internal sealed partial class UnitOfWork
{
    private const int MaxRepeats = 3;
    private const string Marker = "portaqor_next";
    private static readonly TimeSpan FinalTime = TimeSpan.FromSeconds(10);

    private readonly IDatabase _database;
    private readonly IChangeSignal _signal;
    private readonly ILogger _logger;
    private readonly JobLease? _lease;
    private readonly Lock _lock = new();
    private readonly List<Statement> _statements = [];
    private readonly HashSet<string> _hints = new(StringComparer.Ordinal);
    private readonly List<Action> _committed = [];
    private Func<NpgsqlConnection, CancellationToken, Task<bool>>? _wasCommitted;
    private bool _sealed;

    internal UnitOfWork(IDatabase database, IChangeSignal signal, ILogger logger, JobLease? lease)
    {
        _database = database;
        _signal = signal;
        _logger = logger;
        _lease = lease;
    }

    /// <summary>
    /// Adds a statement. Within a phase the order of the calls is kept. With a lease the ownership of the job is checked first, by
    /// this class.
    /// </summary>
    /// <param name="phase">Decides the place in the batch.</param>
    /// <param name="sql">One statement with <c>$1, $2 …</c>. It must not contain values.</param>
    /// <param name="parameters">Values with a type. They are used again when the batch is repeated.</param>
    /// <param name="read">
    /// Reads the rows of this statement, which must be a SELECT or have RETURNING. It can run more than once and before the commit is certain, so it must only assign, never
    /// add up.
    /// </param>
    public void Add(WorkPhase phase, string sql, IReadOnlyList<NpgsqlParameter> parameters, Func<DbDataReader, CancellationToken, Task>? read = null)
    {
        lock (_lock)
        {
            ThrowIfSealed();
            _statements.Add(new Statement(phase, sql, parameters, read));
        }
    }

    /// <summary>Rings after the commit. A repeated hint is sent once.</summary>
    public void Ring(string hint)
    {
        lock (_lock)
        {
            ThrowIfSealed();
            _hints.Add(hint);
        }
    }

    /// <summary>
    /// Runs after a certain commit, before <see cref="CommitAsync"/> returns. It must be quick. An exception is logged and changes
    /// nothing, because the work is stored.
    /// </summary>
    public void OnCommitted(Action action)
    {
        lock (_lock)
        {
            ThrowIfSealed();
            _committed.Add(action);
        }
    }

    /// <summary>
    /// How to find out whether the commit happened when the connection broke during it: a query for something that only this unit of
    /// work writes. True ends the work as stored, false sends it again. The last call wins. Without it a lost answer throws
    /// <see cref="CommitUnknownException"/>.
    /// </summary>
    /// <remarks>
    /// After true the <c>read</c> callbacks may not have run. When a caller needs what they read, and the statements can safely run
    /// twice, let this return false.
    /// </remarks>
    public void VerifyWith(Func<NpgsqlConnection, CancellationToken, Task<bool>> wasCommitted)
    {
        lock (_lock)
        {
            ThrowIfSealed();
            _wasCommitted = wasCommitted;
        }
    }

    /// <summary>
    /// Stores everything, or throws and stores nothing. The exceptions:
    /// <see cref="JobLostException"/>, <see cref="KeyTakenException"/>,
    /// <see cref="PortaqorException"/> with <see cref="ErrorCode.Limited"/>, <see cref="ErrorCode.Conflict"/> or
    /// <see cref="ErrorCode.Unavailable"/>, and <see cref="CommitUnknownException"/> when it cannot be found out whether the commit
    /// happened. Every other database error is a mistake in Portaqor and passes unchanged.
    /// </summary>
    /// <param name="cancellationToken">
    /// Ends waiting. A cancellation during the batch can come too late to stop the commit, so it throws <see cref="CommitUnknownException"/>.
    /// </param>
    public Task CommitAsync(CancellationToken cancellationToken) => StoreAsync(insist: false, cancellationToken);

    /// <summary>
    /// The same for work whose effects outside have already happened: the end of an operation, a step, a wait and the end of an attempt. It
    /// takes no token, because a page that goes away must not lose it. When PostgreSQL cannot be reached it tries for 10 seconds, so that a
    /// short restart of the server costs nothing.
    /// </summary>
    public async Task CommitFinalAsync()
    {
        using var limit = new CancellationTokenSource(FinalTime);
        await StoreAsync(insist: true, limit.Token);
    }

    private async Task StoreAsync(bool insist, CancellationToken cancellationToken)
    {
        List<Statement> statements;
        lock (_lock)
        {
            ThrowIfSealed();
            _sealed = true;
            // OrderBy is stable, so the order within a phase stays.
            statements = [.. _statements.OrderBy(statement => statement.Phase)];
        }

        if (statements.Count > 0) await SendAsync(statements, insist, cancellationToken);
        foreach (var action in _committed)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                LogActionFailed(_logger, exception);
            }
        }

        foreach (var hint in _hints) _signal.Ring(hint);
    }

    private async Task SendAsync(List<Statement> statements, bool insist, CancellationToken cancellationToken)
    {
        // True: a batch has left, and its end is not known.
        var lost = false;
        var conflicts = 0;
        var outages = 0;
        var pause = TimeSpan.Zero;
        Exception? outage = null;
        while (true)
        {
            var sent = false;
            try
            {
                await Task.Delay(pause, cancellationToken);
                await using var connection = await _database.OpenAsync(cancellationToken);
                if (lost && await _wasCommitted!(connection, cancellationToken)) return;
                await using var batch = CreateBatch(connection, statements);
                sent = true;
                await RunAsync(batch, new(statements.Select(statement => statement.Read).OfType<Func<DbDataReader, CancellationToken, Task>>()), cancellationToken);
                return;
            }
            catch (OperationCanceledException exception)
            {
                if (sent || lost) throw new CommitUnknownException(exception);
                if (insist) throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL could not be reached in time.", outage ?? exception);
                throw;
            }
            catch (Exception exception) when (IsOutage(exception))
            {
                if (sent && _wasCommitted is null) throw new CommitUnknownException(exception);
                lost |= sent;
                if (!insist && !lost) throw;
                if (!insist && outages == MaxRepeats) throw new CommitUnknownException(exception);
                LogOutage(_logger, exception.Message);
                outage = exception;
                pause = TimeSpan.FromMilliseconds(Math.Min(100 << outages, 1000));
                outages = Math.Min(outages + 1, 4);
            }
            catch (Exception exception) when (DatabaseErrors.CanRepeat(exception) && conflicts < MaxRepeats)
            {
                pause = TimeSpan.FromMilliseconds(Random.Shared.Next(10, 50) << conflicts);
                conflicts++;
                LogRepeat(_logger, conflicts, exception.Message);
            }
            catch (PostgresException exception) when (lost)
            {
                // The server can still have been busy with the first batch when it was asked. The repetition then waited for that batch and was
                // refused because of it, so the answer now is the final one.
                if (await WasCommittedAsync(cancellationToken)) return;
                if (!DatabaseErrors.IsRefusal(exception)) throw new CommitUnknownException(exception);
                if (DatabaseErrors.TryTranslate(exception, out var refusal)) throw refusal;
                throw;
            }
            catch (Exception exception) when (DatabaseErrors.TryTranslate(exception, out var translated))
            {
                throw translated;
            }
        }
    }

    private async Task<bool> WasCommittedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken);
            return await _wasCommitted!(connection, cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException || IsOutage(exception))
        {
            throw new CommitUnknownException(exception);
        }
    }

    private static bool IsOutage(Exception exception) =>
        exception is PortaqorException { Code: ErrorCode.Unavailable } || DatabaseErrors.IsLostConnection(exception);

    private NpgsqlBatch CreateBatch(NpgsqlConnection connection, List<Statement> statements)
    {
        var batch = connection.CreateBatch();
        if (_lease is { } lease)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(
                """
                SELECT portaqor.require((
                    SELECT true FROM portaqor.job
                     WHERE id = $1 AND attempt = $2 AND worker_id = $3 AND state = 'running'
                       FOR NO KEY UPDATE), 'PQ001')
                """)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { TypedValue = lease.JobId },
                    new NpgsqlParameter<int> { TypedValue = lease.Attempt },
                    new NpgsqlParameter<Guid> { TypedValue = lease.InstanceId },
                },
            });
        }

        foreach (var statement in statements)
        {
            // Npgsql leaves out statements without columns and does not say which statement a result belongs to.
            if (statement.Read is not null) batch.BatchCommands.Add(new NpgsqlBatchCommand($"SELECT 1 AS {Marker}"));
            var command = new NpgsqlBatchCommand(statement.Sql);
            // A parameter belongs to one command, and the batch may be sent again.
            foreach (var parameter in statement.Parameters) command.Parameters.Add(parameter.Clone());
            batch.BatchCommands.Add(command);
        }

        return batch;
    }

    private static async Task RunAsync(NpgsqlBatch batch, Queue<Func<DbDataReader, CancellationToken, Task>> readers, CancellationToken cancellationToken)
    {
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        var isNext = false;
        do
        {
            if (isNext) await readers.Dequeue()(reader, cancellationToken);
            isNext = !isNext && reader.FieldCount == 1 && reader.GetName(0) == Marker;
        }
        while (await reader.NextResultAsync(cancellationToken));
    }

    private void ThrowIfSealed()
    {
        if (_sealed) throw new InvalidOperationException("This work is already stored or has failed. Await everything that a handler starts before it returns.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "PostgreSQL asked to repeat a unit of work, repetition {Repeat}: {Reason}")]
    private static partial void LogRepeat(ILogger logger, int repeat, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "PostgreSQL cannot be reached for a commit. Trying again: {Reason}")]
    private static partial void LogOutage(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "An action after a commit failed.")]
    private static partial void LogActionFailed(ILogger logger, Exception exception);

    private sealed record Statement(
        WorkPhase Phase, string Sql, IReadOnlyList<NpgsqlParameter> Parameters, Func<DbDataReader, CancellationToken, Task>? Read);
}

/// <summary>
/// The connection broke during a commit, and it could not be found out whether the work is stored. Never report success, and never
/// say that nothing happened.
/// </summary>
internal sealed class CommitUnknownException(Exception innerException)
    : Exception("It is not known whether a unit of work was stored.", innerException);

/// <summary>Makes units of work. Singleton.</summary>
internal sealed class WorkUnits(IDatabase database, IChangeSignal signal, ILogger<UnitOfWork> logger)
{
    /// <param name="lease">With a lease nothing is stored when another worker owns the job by then.</param>
    public UnitOfWork Begin(JobLease? lease = null) => new(database, signal, logger, lease);
}
