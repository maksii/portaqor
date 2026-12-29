using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

internal sealed class JobStarter(IDatabase database, PortaqorSettings settings, Registrations registrations) : IJobStarter
{
    private const string Columns = """
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, contact_id, originator_name,
            is_public, public_key_hash, run_after, max_failures, reference, trace_id, record_table, record_id, file_id, context, input, single_key, single_checked,
            lock_name, lock_hash, lock_checked)
        SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, now() + CASE WHEN $11 > interval '0' THEN $11 ELSE interval '-5 seconds' END, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23, $24

        """;

    private const string Insert = Columns + " ON CONFLICT (id) DO NOTHING";

    /// <summary>Only when the event before it in the same unit of work belongs to this job.</summary>
    private const string InsertForEvent = Columns + " FROM portaqor.incoming_event WHERE key_hash = $25 AND job_id = $1 ON CONFLICT (id) DO NOTHING";

    private const string ContactLock =
        "SELECT pg_advisory_xact_lock(hashtextextended('job-start/' || $1::text || '/' || $2::text || '/' || $3::uuid::text, 0))";

    // Both counts leave out the types that are switched off. Their jobs wait for an operator, and would otherwise keep people from all other work.
    private const string ContactCount = """
        SELECT count(*) FROM (
            SELECT 1 FROM portaqor.job
             WHERE environment = $1 AND site = $2 AND contact_id = $3 AND finished_at IS NULL AND job_type <> ALL ($4) LIMIT $5) x
        """;

    private const string PublicLock = "SELECT pg_advisory_xact_lock(hashtextextended('job-start-public/' || $1::text || '/' || $2::text, 0))";

    private const string PublicCount = """
        SELECT count(*) FROM (
            SELECT 1 FROM portaqor.job
             WHERE environment = $1 AND site = $2 AND is_public AND finished_at IS NULL AND job_type <> ALL ($3) LIMIT $4) x
        """;

    private readonly string[] _disabled = [.. registrations.DisabledJobs.Keys];

    public void Add(UnitOfWork work, JobStart start)
    {
        var site = start.Sites[0];
        var originator = start.Originator;
        var isPublic = originator.Kind is OriginatorKind.Visitor;
        if (isPublic && start.VisitorKeyHash is null) throw new InvalidOperationException("A visitor needs a key to start a job, or nobody could follow it.");
        if (start.CheckLimit) AddLimit(work, site, originator);
        var context = new StoredContext(start.Information, start.EventId)
        {
            PublicStart = start.PublicStart,
            LiveProgressBytes = start.Job is { LiveProgressBytes: < 1024 } job ? job.LiveProgressBytes : null,
            EventJob = start.EventJob,
            ScheduleChild = originator.Kind == OriginatorKind.Schedule,
            Sites = originator.Kind is OriginatorKind.System or OriginatorKind.Schedule ? [.. start.Sites.Select(item => item.Name)] : null,
        };
        List<NpgsqlParameter> parameters =
        [
            DbValue.Of(start.Id), DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(start.Type), DbValue.Of(start.Version),
            DbValue.Of(Kind(originator)), DbValue.Of(originator.ContactId), DbValue.Of(originator.Name),
            DbValue.Of(isPublic), DbValue.Bytes(isPublic ? start.VisitorKeyHash : null),
            DbValue.Of(start.Delay), DbValue.Of(start.MaxFailures), DbValue.Of(start.Reference), DbValue.Of(start.TraceId),
            DbValue.Of(start.Record?.Table), DbValue.Of(start.Record?.Id), DbValue.Of(start.FileId),
            DbValue.Json(context.Write()), DbValue.Json(start.Input), DbValue.Bytes(start.SingleKey), DbValue.Of(start.IsSingleChecked),
            DbValue.Of(start.Lock?.Name), DbValue.Bytes(start.Lock?.Hash), DbValue.Of(start.IsLockChecked),
        ];
        if (start.EventKeyHash is { } key) parameters.Add(DbValue.Bytes(key));
        work.Add(WorkPhase.Write, start.EventKeyHash is null ? Insert : InsertForEvent, parameters);
        if (start is { Lock: not null, NeedsLockNow: true }) ExclusiveLocks.AddTake(work, start.Id, start.LockedBy);
        ShownJobs.Add(work, start.Job, site, start.Id, start.Record);
        work.Ring(Hints.Job);
    }

    public Task CheckLimitAsync(CallState call, CancellationToken cancellationToken) => CheckLimitAsync(call, 0, cancellationToken);

    /// <remarks><c>unsaved</c>: Jobs that the call has started and not stored yet.</remarks>
    public async Task CheckLimitAsync(CallState call, int unsaved, CancellationToken cancellationToken)
    {
        if (Limit(call.Site, call.Originator) is not var (_, count, parameters, limit)) return;
        long unfinished;
        using (call.Timings.Measure(CallPart.Database))
            unfinished = (await database.QueryAsync(count, [.. parameters, DbValue.Of(_disabled), DbValue.Of(limit)], reader => reader.GetInt64(0), cancellationToken))[0];
        if (unfinished + unsaved >= limit) throw new PortaqorException(ErrorCode.Limited, $"The originator has {limit} unfinished jobs.");
    }

    /// <summary>Value of the columns <c>originator_kind</c>.</summary>
    public static string Kind(Originator originator) => originator.Kind switch
    {
        OriginatorKind.Contact => "contact",
        OriginatorKind.Visitor => "visitor",
        OriginatorKind.System => "system",
        _ => "schedule",
    };

    private void AddLimit(UnitOfWork work, SiteRuntime site, Originator originator)
    {
        if (Limit(site, originator) is not var (take, count, parameters, limit)) return;
        work.Add(WorkPhase.Limit, take, parameters);
        // The limit is the last parameter of the count.
        work.Add(WorkPhase.Limit, $"SELECT portaqor.require(({count}) < ${parameters.Length + 2}, 'PQ002')", [.. parameters, DbValue.Of(_disabled), DbValue.Of(limit)]);
    }

    /// <summary>Null for systems and schedules, which have no limit.</summary>
    private (string Lock, string Count, NpgsqlParameter[] Parameters, int Limit)? Limit(SiteRuntime site, Originator originator) => originator.Kind switch
    {
        OriginatorKind.Contact => (ContactLock, ContactCount, [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(originator.ContactId!.Value)],
            settings.Workers.UnfinishedPerContact),
        OriginatorKind.Visitor => (PublicLock, PublicCount, [DbValue.Of(site.Environment.Name), DbValue.Of(site.Name)], settings.Workers.UnfinishedPublicPerSite),
        _ => null,
    };
}
