using System.Text.Json;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Work in other systems that starts at most once, and questions that are repeated until there is an answer.</summary>
internal sealed partial class JobRun
{
    /// <summary>Marks that this attempt has stored. Those of the attempts before are among the finished steps.</summary>
    private readonly HashSet<string> _marks = [];

    /// <summary>The name under which the start of a step is stored before it runs.</summary>
    public static string StartedMark(string name) => $"{name}/started";

    public static string ConfirmingMark(string name) => $"{name}/confirming";

    public async Task<TValue> StartOnceAsync<TValue>(
        string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<(bool IsFound, TValue Value)>> confirm,
        Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(confirmFor, TimeSpan.Zero);
        if (_inStep.Value) throw new InvalidOperationException("Start work outside a step. StartOnceAsync is a step itself.");
        var fullName = FullName(name);
        var mark = StartedMark(fullName);
        var clock = ConfirmingMark(fullName);
        return await OnceAsync<TValue>(name, fullName, mark, clock, async (started, age) =>
        {
            Exception? failure = null;
            if (!started)
            {
                // From here on the work may exist, whatever happens to this process.
                await MarkAsync(mark, cancellationToken);
                var attempt = await TryStartAsync(Call, start, run => RunStepAsync(fullName, run, cancellationToken), () => UnmarkAsync(mark, cancellationToken), cancellationToken);
                if (attempt.Failure is null) return attempt.Result;
                failure = attempt.Failure;
                LogStartUnclear(services.Logger, fullName, Lease.JobId, services.Redactor.Describe(failure));
            }

            // Losing a worker before the first probe costs no confirmation time. Once this mark commits
            // every retry uses its original database time, even if a probe or a worker fails.
            if (age is null) await MarkAsync(clock, cancellationToken);
            var context = new StepContext($"{Lease.JobId:D}/{fullName}");
            var (isFound, value) = await AskAsync(
                clock, age, async token => (await confirm(context, token)) is { IsFound: true } found ? found : default, every, confirmFor, passOutages: true, cancellationToken);
            if (!isFound)
            {
                throw new PermanentJobException($"The step '{name}' was started, and it is not known whether the other system has done it.", failure) { Code = ErrorCodes.Text(ErrorCode.OutcomeUnknown) };
            }

            return await RunStepAsync(fullName, (_, _) => Task.FromResult(value), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Only a failure of the start callback can lead directly to confirmation. Errors storing its result
    /// belong to the step and must still reach the worker. The in-memory run uses the same distinction.
    /// </summary>
    internal static async Task<(TValue Result, Exception? Failure)> TryStartAsync<TValue>(
        CallState call, Func<StepContext, CancellationToken, Task<TValue>> start, Func<Func<StepContext, CancellationToken, Task<TValue>>, Task<TValue>> runStep,
        Func<Task> unmark, CancellationToken cancellationToken)
    {
        var watch = new EffectWatch();
        Exception? failure = null;
        try
        {
            return (await runStep(WatchAsync), null);
        }
        catch (Exception exception) when (ReferenceEquals(exception, failure))
        {
            if (watch.ProvesNothingHappened(exception))
            {
                await unmark();
                throw;
            }

            // The handler has decided what this answer means, or there is no time left to ask. The next attempt then only confirms.
            if (cancellationToken.IsCancellationRequested || call.Gate.IsClosed || exception is PermanentJobException or PortaqorException { Code: ErrorCode.Denied or ErrorCode.Invalid }) throw;
            return (default!, exception);
        }

        async Task<TValue> WatchAsync(StepContext step, CancellationToken token)
        {
            try
            {
                return await call.Effects.WatchAsync(watch, () => start(step, token));
            }
            catch (Exception exception)
            {
                failure = exception;
                throw;
            }
        }
    }

    public async Task<TValue> PollAsync<TValue>(
        string name, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> probe, Backoff every, TimeSpan deadline, TValue none, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(every);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        CheckWait(deadline);
        var fullName = FullName(name);
        var mark = $"{fullName}/since";
        return await OnceAsync<TValue>(name, fullName, mark, mark, async (_, age) =>
        {
            if (age is null) await MarkAsync(mark, cancellationToken);
            var (isFound, value) = await AskAsync(mark, age, probe, every, deadline, passOutages: false, cancellationToken);
            // Also stored when there was no answer: the handler goes on without it, and has to do so in every later attempt.
            return await RunStepAsync(fullName, (_, _) => Task.FromResult(isFound ? value : none), cancellationToken);
        }, cancellationToken);
    }

    /// <summary>As the beginning of <see cref="StepAsync"/>: the stored result, or the code. Reserve the step and its marks together.</summary>
    private async Task<TValue> OnceAsync<TValue>(string name, string fullName, string mark, string clock, Func<bool, TimeSpan?, Task<TValue>> run, CancellationToken cancellationToken)
    {
        await Call.Gate.PassAsync(cancellationToken);
        bool first;
        lock (_lock)
        {
            first = Lease.Attempt > 1 && _used.Count == 0 && _finished is null;
            if (_used.Contains(fullName) || _used.Contains(mark) || _used.Contains(clock)) throw new InvalidOperationException($"The step '{name}' was used twice. Include a number in a loop.");
            _used.UnionWith([fullName, mark, clock]);
        }

        try
        {
            // The first step on resumption may be the only one before another long pause. Ask only for its result or the age of
            // its mark. Leave the cache of all results to the next step, if there is one.
            if (first)
            {
                var question = await ReadQuestionAsync(fullName, mark, clock, cancellationToken);
                if (question is { Done: true }) return JsonSerializer.Deserialize<TValue>(question.Value.Result ?? "null"u8, PortaqorJson.Plain)!;
                return await run(question is not null, question?.Age);
            }

            var steps = await LoadStepsAsync(cancellationToken);
            if (steps.TryGetValue(fullName, out var stored)) return JsonSerializer.Deserialize<TValue>(stored ?? "null"u8, PortaqorJson.Plain)!;
            bool started, timed;
            lock (_lock)
            {
                timed = _marks.Contains(clock) || steps.ContainsKey(clock);
                started = timed || _marks.Contains(mark) || steps.ContainsKey(mark);
            }

            return await run(started, timed ? await AgeAsync(clock, cancellationToken) : null);
        }
        catch
        {
            // The handler may catch the error and try again.
            lock (_lock) _used.ExceptWith([fullName, mark, clock]);
            throw;
        }
    }

    /// <summary>
    /// Asks until there is an answer or the time since the mark is over. The last question is asked at the end of that time. A long pause gives the
    /// worker back, and the next attempt goes on here.
    /// </summary>
    /// <remarks>
    /// <c>passOutages</c>: a question that could not be asked says nothing, so the job comes back after the outage, however long it is. Otherwise it
    /// counts as no answer.
    /// </remarks>
    private async Task<(bool IsFound, TValue Value)> AskAsync<TValue>(
        string mark, TimeSpan? age, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> ask, Backoff every, TimeSpan limit, bool passOutages, CancellationToken cancellationToken)
    {
        // By the clock of the database, which wrote the mark. An attempt can run on another computer.
        var before = age ?? await AgeAsync(mark, cancellationToken);
        var began = services.Time.GetTimestamp();
        while (true)
        {
            await Call.Gate.PassAsync(cancellationToken);
            var isLast = before + services.Time.GetElapsedTime(began) >= limit;
            try
            {
                var answer = await ask(cancellationToken);
                Call.Gate.ThrowIfClosed();
                if (answer.IsFound) return answer;
            }
            catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable && !passOutages && !Call.Gate.IsClosed)
            {
                var reason = services.Redactor.Describe(exception);
                LogNoAnswer(services.Logger, mark, Lease.JobId, reason);
            }

            if (isLast) return default;
            var here = services.Time.GetElapsedTime(began);
            var pause = every.After(before + here, limit - before - here);
            // Only a job can be queued for later. The work of an event or of the end of a job is short.
            if (Call.Kind is CallKind.Job && (pause >= services.Times.LongPause || here + pause > services.Times.PollInPlace) && pause > TimeSpan.Zero)
                await PauseAsync($"~{mark}", pause);
            await Task.Delay(pause, services.Time, cancellationToken);
        }
    }

    private async Task<(bool Done, byte[]? Result, TimeSpan? Age)?> ReadQuestionAsync(string name, string mark, string clock, CancellationToken cancellationToken)
    {
        using var measurement = Call.Timings.Measure(CallPart.Database);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(services.Times.QueryLimit);
        var found = await services.Database.QueryAsync(
            """
            SELECT name = $2, result, CASE WHEN name = $4 THEN GREATEST(0, EXTRACT(EPOCH FROM clock_timestamp() - finished_at))::float8 END
              FROM portaqor.job_step WHERE job_id = $1 AND name IN ($2, $3, $4)
             ORDER BY name = $2 DESC, name = $4 DESC LIMIT 1
            """, [DbValue.Of(Lease.JobId), DbValue.Of(name), DbValue.Of(mark), DbValue.Of(clock)],
            reader => (reader.GetBoolean(0), reader.Get<byte[]>(1), reader.IsDBNull(2) ? (TimeSpan?)null : TimeSpan.FromSeconds(reader.GetDouble(2))), limit.Token);
        return found is [var row] ? row : null;
    }

    private async Task MarkAsync(string mark, CancellationToken cancellationToken)
    {
        var work = services.Units.Begin(Lease);
        work.Add(WorkPhase.Write, JobSql.StepSave, [DbValue.Of(Lease.JobId), DbValue.Of(mark), DbValue.Of(Lease.Attempt), DbValue.Json("true"u8.ToArray()), DbValue.Of(0)]);
        work.VerifyWith(async (connection, token) => await FindMarkAsync(connection, mark, token));
        await Call.CommitAsync(work, cancellationToken);
        lock (_lock) _marks.Add(mark);
    }

    private async Task UnmarkAsync(string mark, CancellationToken cancellationToken)
    {
        // When this fails, the mark stays, and the next attempt only confirms.
        var work = services.Units.Begin(Lease);
        work.Add(WorkPhase.Write, "DELETE FROM portaqor.job_step WHERE job_id = $1 AND name = $2 AND attempt = $3", [DbValue.Of(Lease.JobId), DbValue.Of(mark), DbValue.Of(Lease.Attempt)]);
        work.VerifyWith(async (connection, token) => !await FindMarkAsync(connection, mark, token));
        // The attempt may be over already, for example at its time limit. Nothing was sent, so this is still true and worth storing.
        _ = cancellationToken;
        try
        {
            await Call.CommitFinalAsync(work);
        }
        catch (Exception exception) when (exception is not JobLostException)
        {
            var reason = services.Redactor.Describe(exception);
            LogMarkStays(services.Logger, mark, Lease.JobId, reason);
            return;
        }

        lock (_lock) _marks.Remove(mark);
    }

    private async Task<bool> FindMarkAsync(NpgsqlConnection connection, string mark, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.job_step WHERE job_id = $1 AND name = $2 AND attempt = $3)", connection)
        {
            Parameters = { DbValue.Of(Lease.JobId), DbValue.Of(mark), DbValue.Of(Lease.Attempt) },
        };
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<TimeSpan> AgeAsync(string mark, CancellationToken cancellationToken)
    {
        using var measurement = Call.Timings.Measure(CallPart.Database);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(services.Times.QueryLimit);
        var found = await services.Database.QueryAsync(
            "SELECT GREATEST(0, EXTRACT(EPOCH FROM clock_timestamp() - finished_at))::float8 FROM portaqor.job_step WHERE job_id = $1 AND name = $2",
            [DbValue.Of(Lease.JobId), DbValue.Of(mark)], reader => reader.GetDouble(0), limit.Token);
        // Without its row the job was taken away or its data was erased.
        return found is [var seconds] ? TimeSpan.FromSeconds(seconds) : throw new JobLostException();
    }
}
