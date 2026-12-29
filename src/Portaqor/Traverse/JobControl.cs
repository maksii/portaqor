using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

internal sealed class JobControl(Registrations registrations, IServiceProvider services, JobResubmission resubmission, SingleJobs singles, IInstance instance) : IJobControl
{
    /// <summary>What a page finds in <c>error.reason</c> after <see cref="JobContext.DisallowCancelAsync"/>.</summary>
    public const string TooLate = "too_late";

    public static void RequireAnnouncement(IInstance instance)
    {
        if (!instance.Announced.IsCompletedSuccessfully)
            throw new PortaqorException(ErrorCode.Unavailable, "PostgreSQL has not confirmed the work after the end of jobs yet.");
    }

    public void Cancel(UnitOfWork work, Guid jobId, string by, bool evenIfTooLate = false)
    {
        // Staff can reach this instance during startup. The offline erasure command has no running instance.
        if (by != "erase" && !instance.Announced.IsCompletedSuccessfully && registrations.StoredJobs.Any(job => job.HasEndWork)) RequireAnnouncement(instance);
        work.Add(WorkPhase.JobRow, JobSql.UnfinishedGuard, [DbValue.Of(jobId)]);
        if (evenIfTooLate) work.Add(WorkPhase.JobRow, JobSql.ReopenCancel, [DbValue.Of(jobId)]);
        AddCancel(work, jobId, by, null);
    }

    /// <summary>The same without an error for a job that has ended.</summary>
    /// <remarks>
    /// <c>ended</c>: Receives the job when it ended at once. With a list this end gets an audit entry, in the same commit. Staff, commands and erasure
    /// write their own entry and give none.
    /// </remarks>
    public static void AddCancel(UnitOfWork work, Guid jobId, string by, List<EndedJob>? ended)
    {
        work.Add(WorkPhase.JobRow, JobSql.CancelGuard, [DbValue.Of(jobId)]);
        work.Add(
            WorkPhase.JobRow, JobSql.Cancel, [DbValue.Of(jobId), DbValue.Of(by), DbValue.Of(ended is not null)], ended is null ? null : EndedJob.ReadInto(ended));
        work.Ring(Hints.Cancel + jobId.ToString("D"));
        // Another job can wait for the lock of this one.
        work.Ring(Hints.Job);
        work.Ring(Hints.Event);
    }

    /// <summary>Stores an input and wakes the job when it waits for it. A job that has ended is a conflict, more than 100 unused inputs reach a limit.</summary>
    /// <remarks>
    /// <c>value</c>: From <see cref="InputContract.Write"/>. After a lost answer the unit of work is verified by the input. A later
    /// <see cref="UnitOfWork.VerifyWith"/> of the whole unit takes its place.
    /// </remarks>
    public static void AddInput(UnitOfWork work, Guid jobId, string name, byte[] value, Originator from)
    {
        var id = DbValue.Of(jobId);
        var inputId = Guid.CreateVersion7();
        work.Add(WorkPhase.JobRow, JobSql.UnfinishedGuard, [id]);
        work.Add(WorkPhase.JobRow, JobSql.InputLimit, [id]);
        work.Add(
            WorkPhase.JobRow, JobSql.InputInsert,
            [id, DbValue.Of(name), DbValue.Json(value), DbValue.Of(JobStarter.Kind(from)), DbValue.Of(from.ContactId), DbValue.Of(from.Name), DbValue.Of(inputId)]);
        // Sending the batch again would be refused when the job has ended meanwhile, although the input is stored.
        work.VerifyWith(async (connection, cancellationToken) =>
        {
            await using var command = new Npgsql.NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM portaqor.job_input WHERE id = $1)", connection)
            {
                Parameters = { DbValue.Of(inputId) },
            };
            return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        });
        work.Add(WorkPhase.JobRow, JobSql.InputWake, [id, DbValue.Of(name)]);
        work.Ring(Hints.Job);
        work.Ring(Hints.Event);
    }

    public void Retry(UnitOfWork work, Guid jobId, string by)
    {
        work.Add(WorkPhase.JobRow, JobSql.RetryGuard, [DbValue.Of(jobId)]);
        work.Add(WorkPhase.JobRow, ScheduleSql.LockForRetry, [DbValue.Of(jobId)]);
        work.Add(WorkPhase.JobRow, ScheduleSql.Retry, [DbValue.Of(jobId)]);
        work.Add(WorkPhase.JobRow, JobSql.Retry, [DbValue.Of(jobId), DbValue.Of(by)]);
        work.Ring(Hints.Job);
        work.Ring(Hints.Event);
    }

    public void Release(UnitOfWork work, Guid jobId, string by)
    {
        work.Add(WorkPhase.JobRow, JobSql.Release, [DbValue.Of(jobId), DbValue.Of(by)]);
        work.Ring(Hints.Job);
    }

    public Task<Guid> ResubmitAsync(UnitOfWork work, Guid jobId, long revision, string by, CancellationToken cancellationToken) =>
        resubmission.AddAsync(work, jobId, revision, by, cancellationToken);

    public async Task PrepareScheduleAsync(string schedule, CancellationToken cancellationToken)
    {
        if (registrations.Schedules.TryGetValue(schedule, out var definition) && registrations.Jobs.TryGetValue(definition.JobType, out var job))
        {
            await singles.AdoptAsync(job, definition.Sites[0], cancellationToken);
            if (job.Exclusive is { } exclusive) await singles.AdoptLocksAsync(definition.Sites[0], exclusive.Name, cancellationToken);
        }
    }

    public Guid RunSchedule(UnitOfWork work, string schedule, string? snapshot = null)
    {
        if (!registrations.Schedules.TryGetValue(schedule, out var definition)) throw PortaqorException.InvalidField("schedule", "There is no schedule with this name.");
        var site = definition.Sites[0];
        var id = Guid.CreateVersion7();
        List<Npgsql.NpgsqlParameter> name = [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(definition.Name)];
        work.Add(WorkPhase.Write, ScheduleSql.Lock, name);
        work.Add(WorkPhase.Write, ScheduleSql.ManualGuard, [.. name, DbValue.Bytes(ScheduleRunner.Hash(definition)), DbValue.Of(snapshot)]);
        work.Add(WorkPhase.Write, ScheduleSql.Manual, [.. name, DbValue.Of(id), .. JobOf(definition, new ScheduleRun(null, 0))]);
        if (NeedsLockNow(definition)) ExclusiveLocks.AddTake(work, id, null);
        Show(work, definition, id);
        work.Ring(Hints.Job);
        return id;
    }

    /// <summary>After the statement that starts the job of a schedule, for <c>ShownOn</c>.</summary>
    public void Show(UnitOfWork work, ScheduleDefinition schedule, Guid id)
    {
        if (registrations.Jobs.GetValueOrDefault(schedule.JobType) is { ShownOn.Count: > 0, RecordId: { } record } job && schedule.Input is { } json)
            ShownJobs.Add(work, job, schedule.Sites[0], id, new RowReference(job.Data.Table!, record(job.Input.ReadLenient(json, services))));
    }

    /// <summary>Whether a run is left out while other work has the lock of its job.</summary>
    public bool NeedsLockNow(ScheduleDefinition schedule) => registrations.Jobs.GetValueOrDefault(schedule.JobType)?.Exclusive?.WhenBusy is WhenBusy.Refuse;

    /// <summary>
    /// Type, version, failures, reference, context, input, row and key of the job that a schedule starts, whether it has a key at all, and the same for
    /// its lock.
    /// </summary>
    public IEnumerable<Npgsql.NpgsqlParameter> JobOf(ScheduleDefinition schedule, ScheduleRun run)
    {
        // A job checks at each attempt that its row is still the one of its input, so the row is stored here as well.
        RowReference? record = null;
        byte[]? key = null;
        WorkLock? held = null;
        var job = registrations.Jobs.GetValueOrDefault(schedule.JobType);
        if (schedule.Input is { } json && job is not null && (job.RecordId is not null || job.SingleKey is not null || job.Exclusive is not null))
        {
            var input = job.Input.ReadLenient(json, services);
            if (job.RecordId is { } id) record = new RowReference(job.Data.Table!, id(input));
            key = job.SingleKeyOf(input);
            held = job.LockOf(input);
        }

        var context = StoredContext.Empty with
        {
            Schedule = run, Sites = [.. schedule.Sites.Select(site => site.Name)],
            LiveProgressBytes = job is { LiveProgressBytes: < 1024 } ? job.LiveProgressBytes : null,
        };
        return
        [
            DbValue.Of(schedule.JobType), DbValue.Of(schedule.JobVersion), DbValue.Of(schedule.MaxFailures), DbValue.Of(Reference.New()),
            DbValue.Json(context.Write()), DbValue.Json(schedule.Input), DbValue.Of(record?.Table), DbValue.Of(record?.Id),
            DbValue.Bytes(key), DbValue.Of(job?.SingleKey is not null),
            DbValue.Of(held?.Name), DbValue.Bytes(held?.Hash), DbValue.Of(job?.Exclusive is not null),
        ];
    }
}
