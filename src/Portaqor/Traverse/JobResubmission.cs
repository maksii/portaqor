using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>Checks a fresh submission as the original contact. The caller checks staff access and audits the same transaction.</summary>
internal sealed class JobResubmission(
    IDatabase database, Registrations registrations, SiteRegistry sites, CallFactory calls, AttemptAccess access,
    IServiceScopeFactory scopes, IJobStarter starter, SingleJobs singles)
{
    private const string Eligible = """
        id = $1 AND revision = $2 AND state IN ('succeeded', 'failed') AND resubmitted_as IS NULL
        AND originator_kind = 'contact' AND contact_id IS NOT NULL AND NOT is_public AND file_id IS NULL
        AND (context->>'publicStart')::boolean IS NOT TRUE
        AND input IS NOT NULL AND (record_table IS NULL) = (record_id IS NULL)
        """;

    // Never hold a row lock over a Dataverse call. Compare the source again in the batch that creates the job.
    private const string Read = $"""
        SELECT environment, site, job_type, job_version, contact_id, record_table, record_id, input, context
          FROM portaqor.job WHERE {Eligible}
        """;

    private const string Reserve = $"""
        WITH source AS (
            UPDATE portaqor.job SET resubmitted_as = $3
             WHERE {Eligible}
               AND environment = $4 AND site = $5 AND job_type = $6 AND job_version = $7 AND contact_id = $8
               AND record_table IS NOT DISTINCT FROM $9 AND record_id IS NOT DISTINCT FROM $10 AND input = $11 AND context = $12
         RETURNING id, attempt
        ), line AS (
            INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail)
            SELECT id, 'resubmitted', attempt, jsonb_build_object('by', $13::text, 'jobId', $3::uuid) FROM source
        )
        SELECT portaqor.require(EXISTS (SELECT 1 FROM source), 'PQ004')
        """;

    public async Task<Guid> AddAsync(UnitOfWork work, Guid id, long revision, string by, CancellationToken cancellationToken)
    {
        if (revision is < 1 or > int.MaxValue) throw Ineligible();
        var sources = await database.QueryAsync(Read, [DbValue.Of(id), DbValue.Of((int)revision)], reader => new
        {
            Environment = reader.GetString(0),
            Site = reader.GetString(1),
            Type = reader.GetString(2),
            Version = reader.GetInt32(3),
            Contact = reader.GetGuid(4),
            Record = reader.IsDBNull(5) ? (RowReference?)null : new RowReference(reader.GetString(5), reader.GetGuid(6)),
            Input = reader.GetFieldValue<byte[]>(7),
            Context = reader.GetFieldValue<byte[]>(8),
        }, cancellationToken);
        if (sources is not [var source] || sites.Find(source.Site) is not { } site || site.Environment.Name != source.Environment
            || !registrations.Jobs.TryGetValue(source.Type, out var job) || !job.Resubmittable || !job.Sites.Contains(site)
            || job.Version != source.Version || job.Public is not null || job.File is not null
            || !job.MatchesTarget(source.Record)) throw Ineligible();

        await using var scope = scopes.CreateAsyncScope();
        var call = calls.Create(new CallStart
        {
            Kind = CallKind.JobRequest,
            Site = site,
            Name = job.Label,
            Definition = job,
            Originator = new Originator(OriginatorKind.Contact, source.Contact),
            Reference = Reference.New(),
            Information = StoredContext.Read(source.Context).Information,
            Services = scope.ServiceProvider,
        });
        using var logs = call.BeginLogScope();
        try
        {
            call.Input = job.Input.Read(source.Input, call.Services);
        }
        catch (PortaqorException exception) when (exception.Code == ErrorCode.Invalid)
        {
            throw Ineligible();
        }

        call.Allow(await access.DecideAsync(call, job, call.Input, source.Record, fresh: true, cancellationToken, isStart: true));
        await singles.AdoptAsync(job, site, cancellationToken);
        if (job.Exclusive is { } exclusive) await singles.AdoptLocksAsync(site, exclusive.Name, cancellationToken);
        var start = JobStart.For(call, job, call.Input) with { CheckLimit = true };
        work.Add(WorkPhase.JobRow, Reserve,
            [
                DbValue.Of(id), DbValue.Of((int)revision), DbValue.Of(start.Id), DbValue.Of(source.Environment), DbValue.Of(site.Name),
                DbValue.Of(job.Name), DbValue.Of(job.Version), DbValue.Of(source.Contact), DbValue.Of(source.Record?.Table),
                DbValue.Of(source.Record?.Id), DbValue.Json(source.Input), DbValue.Json(source.Context), DbValue.Of(by),
            ]);
        starter.Add(work, start);
        work.Add(WorkPhase.Write, "UPDATE portaqor.job SET resubmitted_from = $1 WHERE id = $2", [DbValue.Of(id), DbValue.Of(start.Id)]);
        return start.Id;
    }

    private static PortaqorException Ineligible() => new(ErrorCode.Conflict, "This job cannot be submitted again.");
}
