using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Finds the key of jobs that an instance without <c>OneAtATime</c> has stored: one of an older version, or of an application that did not have the rule
/// yet. After that the unique index protects them as every other job. A job whose key belongs to another unfinished one waits for its end.
/// </summary>
internal sealed class SingleJobs(IDatabase database, Registrations registrations, IServiceProvider services)
{
    private const int Rows = 200;

    /// <summary>$1 type, $2 lowest and $3 highest version, $4 environment and $5 site or null, $6 ID after which to look, $7 rows.</summary>
    private const string Find = """
        SELECT id, job_version, input FROM portaqor.job
         WHERE job_type = $1 AND finished_at IS NULL AND NOT single_checked AND job_version BETWEEN $2 AND $3
           AND ($4::text IS NULL OR (environment = $4 AND site = $5)) AND id > $6
         ORDER BY id LIMIT $7
        """;

    /// <summary>
    /// $1 jobs, $2 their keys or null. Between two with one key the running one goes first, then the older one. The other one stays unchecked, and its time
    /// moves on until the first has ended. Who gets the key and never ran starts at once: its time was only moved for this look.
    /// </summary>
    private const string Adopt = """
        WITH mine AS (
            SELECT j.id, m.key, m.key IS NULL OR (
                       row_number() OVER (PARTITION BY j.environment, j.site, j.job_type, m.key ORDER BY j.state <> 'running', j.id) = 1
                       AND NOT EXISTS (SELECT 1 FROM portaqor.job o
                                        WHERE (o.environment, o.site, o.job_type, o.single_key) = (j.environment, j.site, j.job_type, m.key) AND o.finished_at IS NULL)) AS free
              FROM unnest($1::uuid[], $2::bytea[]) AS m (id, key) JOIN portaqor.job j ON j.id = m.id
             WHERE j.finished_at IS NULL AND NOT j.single_checked
        )
        UPDATE portaqor.job j
           SET single_checked = m.free, single_key = CASE WHEN m.free THEN m.key END,
               run_after = CASE WHEN NOT m.free THEN clock_timestamp() + interval '30 seconds'
                                WHEN j.attempt = 0 AND j.run_after <= clock_timestamp() + interval '30 seconds' THEN least(j.run_after, j.created_at - interval '5 seconds')
                                ELSE j.run_after END
          FROM mine m
         WHERE j.id = m.id AND j.finished_at IS NULL AND NOT j.single_checked
           AND (m.free OR (j.state = 'queued' AND j.run_after < clock_timestamp() + interval '20 seconds'))
        RETURNING j.id, j.single_checked
        """;

    private readonly JobDefinition[] _jobs = [.. registrations.Jobs.Values.Where(job => job.SingleKey is not null)];

    /// <summary>Of every site. For the sweep of a worker.</summary>
    /// <returns>How many jobs can go on now.</returns>
    public async Task<int> AdoptAllAsync(CancellationToken cancellationToken)
    {
        var adopted = 0;
        foreach (var job in _jobs) adopted += await AdoptAsync(job, null, cancellationToken);
        return adopted;
    }

    /// <summary>Before a start on this site, which would otherwise not see the job of an older instance.</summary>
    public async Task<int> AdoptAsync(JobDefinition job, SiteRuntime? site, CancellationToken cancellationToken)
    {
        if (job.SingleKey is null) return 0;
        var (adopted, after) = (0, Guid.Empty);
        while (true)
        {
            var found = await database.QueryAsync(
                Find,
                [
                    DbValue.Of(job.Name), DbValue.Of(job.OldestVersion), DbValue.Of(job.Version), DbValue.Of(site?.Environment.Name), DbValue.Of(site?.Name),
                    DbValue.Of(after), DbValue.Of(Rows),
                ],
                reader => (Id: reader.GetGuid(0), Key: KeyOf(job, reader.GetInt32(1), reader.IsDBNull(2) ? [] : reader.GetFieldValue<byte[]>(2))), cancellationToken);
            if (found.Count > 0) adopted += (await SaveAsync(found, cancellationToken)).Count(row => row.IsChecked);
            if (found.Count < Rows) return adopted;
            after = found[^1].Id;
        }
    }

    /// <summary>For a job that this instance has claimed. False: another unfinished job has its key, so it must not run now.</summary>
    public async Task<bool> TryAdoptAsync(JobDefinition job, ClaimedJob claimed, CancellationToken cancellationToken) =>
        await SaveAsync([(claimed.Id, KeyOf(job, claimed.Version, claimed.Input))], cancellationToken) is [(_, true)];

    private async Task<List<(Guid Id, bool IsChecked)>> SaveAsync(List<(Guid Id, byte[]? Key)> jobs, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await database.QueryAsync(
                    Adopt, [DbValue.Of(jobs.Select(job => job.Id)), DbValue.Bytes(jobs.Select(job => job.Key))], reader => (reader.GetGuid(0), reader.GetBoolean(1)), cancellationToken);
            }
            catch (Exception exception) when (DatabaseErrors.IsSecondJob(exception) && attempt < 5)
            {
                // Another start got one of these keys at the same moment. Now the statement sees that job.
            }
        }
    }

    /// <summary>An input that cannot be read has no key. The attempt says what is wrong with it.</summary>
    private byte[]? KeyOf(JobDefinition job, int version, byte[] input)
    {
        try
        {
            return job.SingleKeyOf(job.ReadStored(version, input, services));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
