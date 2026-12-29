using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Finds the key of jobs that an instance without <c>OneAtATime</c> has stored: one of an older version, or of an application that did not have the rule
/// yet. After that the unique index protects them as every other job. A job whose key belongs to another unfinished one waits for its end.
/// The same for the locks of <c>Exclusive</c>.
/// </summary>
internal sealed class SingleJobs(IDatabase database, IInstance instance, Registrations registrations, IServiceProvider services) : IDisposable
{
    private const int Rows = 200;

    /// <summary>
    /// $1 type, $2 lowest and $3 highest version, $4 environment and $5 site or null, $6 whether the last one that was looked at waited and $7 its ID, $8 rows.
    /// The running ones come first: one of them has the key also when it is on another page.
    /// </summary>
    private const string Find = """
        SELECT id, job_version, input, state <> 'running' FROM portaqor.job
         WHERE job_type = $1 AND finished_at IS NULL AND NOT single_checked AND job_version BETWEEN $2 AND $3
           AND ($4::text IS NULL OR (environment = $4 AND site = $5)) AND (state <> 'running', id) > ($6, $7)
         ORDER BY state <> 'running', id LIMIT $8
        """;

    /// <summary>
    /// $1 jobs, $2 their keys or null, $3 this instance. Between two with one key the one that already runs in an instance without the rule goes first, then
    /// one that an instance with the rule has claimed and does not run yet, then the older one. The other one stays unchecked, and its time moves on
    /// until the first has ended. Who gets the key and never ran starts at once: its time was only moved for this look.
    /// </summary>
    private const string Adopt = """
        WITH mine AS (
            SELECT j.id, m.key, m.key IS NULL OR (
                       row_number() OVER (PARTITION BY j.environment, j.site, j.job_type, m.key ORDER BY j.state <> 'running', knows.rule, j.id) = 1
                       AND NOT EXISTS (SELECT 1 FROM portaqor.job o
                                        WHERE (o.environment, o.site, o.job_type, o.single_key) = (j.environment, j.site, j.job_type, m.key) AND o.finished_at IS NULL)) AS free
              FROM unnest($1::uuid[], $2::bytea[]) AS m (id, key) JOIN portaqor.job j ON j.id = m.id
             CROSS JOIN LATERAL (
                 SELECT j.worker_id IS NOT DISTINCT FROM $3
                        OR EXISTS (SELECT 1 FROM portaqor.instance i WHERE i.id = j.worker_id AND j.job_type = ANY (i.single_types)) AS rule) knows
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

    /// <summary>$1 type, $2 lowest and $3 highest version, $4 whether the last one that was looked at did not run and $5 its ID, $6 rows. The running ones first.</summary>
    private const string FindUnlocked = """
        SELECT id, job_version, input, state <> 'running' FROM portaqor.job
         WHERE job_type = $1 AND finished_at IS NULL AND NOT lock_checked AND job_version BETWEEN $2 AND $3 AND (state <> 'running', id) > ($4, $5)
         ORDER BY state <> 'running', id LIMIT $6
        """;

    /// <summary>
    /// $1 jobs, $2 hashes of their locks or null, $3 name, $4 whether the type has <c>OneAtATime</c>, whose look comes afterwards and decides about the time.
    /// A trigger gives a running job its lock if it is free. Any other one takes it with its claim.
    /// </summary>
    private const string AdoptLocks = """
        UPDATE portaqor.job j
           SET lock_checked = true, lock_hash = m.hash, lock_name = CASE WHEN m.hash IS NOT NULL THEN $3 END,
               run_after = CASE WHEN j.attempt = 0 AND (j.single_checked OR NOT $4) AND j.run_after <= clock_timestamp() + interval '30 seconds'
                                THEN least(j.run_after, j.created_at - interval '5 seconds') ELSE j.run_after END
          FROM unnest($1::uuid[], $2::bytea[]) AS m (id, hash)
         WHERE j.id = m.id AND j.finished_at IS NULL AND NOT j.lock_checked
        RETURNING j.id
        """;

    /// <summary>
    /// $1 types with locks, $2 types with a single key. One round trip per sweep, with at most
    /// one hit in each partial index per type. Leave input, versions and ordering to the adoption queries.
    /// </summary>
    private const string UncheckedTypes = """
        SELECT t.name, true FROM unnest($1::text[]) t(name)
         CROSS JOIN LATERAL (
            SELECT 1 FROM portaqor.job WHERE job_type = t.name AND finished_at IS NULL AND NOT lock_checked LIMIT 1) j
        UNION ALL
        SELECT t.name, false FROM unnest($2::text[]) t(name)
         CROSS JOIN LATERAL (
            SELECT 1 FROM portaqor.job WHERE job_type = t.name AND finished_at IS NULL AND NOT single_checked LIMIT 1) j
        """;

    /// <summary>$1 types, $2 environment.</summary>
    private const string HasUnlocked =
        "SELECT EXISTS (SELECT 1 FROM portaqor.job WHERE job_type = ANY ($1) AND environment = $2 AND finished_at IS NULL AND NOT lock_checked)";

    /// <summary>
    /// $1 types that <c>Portaqor:Disabled</c> switches off here. Nobody runs their jobs, so one that only waits must not keep others from working. It keeps its
    /// hash and takes the lock again when somebody claims it. While another instance still offers the type, the job keeps its lock. The lock on the job
    /// keeps a claim out until this has decided.
    /// </summary>
    private const string FreeDisabled = """
        WITH idle AS (
            SELECT j.id FROM portaqor.job j
             WHERE j.id IN (SELECT job_id FROM portaqor.exclusive_lock) AND j.job_type = ANY ($1) AND j.state <> 'running' AND j.finished_at IS NULL
               AND NOT EXISTS (SELECT 1 FROM portaqor.instance i
                                WHERE j.job_type = ANY (i.lock_types) AND i.stopped_at IS NULL AND i.seen_at > now() - interval '1 minute')
               FOR NO KEY UPDATE OF j SKIP LOCKED
        )
        DELETE FROM portaqor.exclusive_lock l USING idle WHERE l.job_id = idle.id RETURNING l.job_id
        """;

    /// <summary>$1 job, $2 whether its type has <c>OneAtATime</c> and $3 <c>Exclusive</c>.</summary>
    private const string IsChecked = """
        SELECT (single_checked OR NOT $2) AND (lock_checked OR NOT $3)
               AND (lock_hash IS NULL OR EXISTS (SELECT 1 FROM portaqor.exclusive_lock l WHERE l.environment = j.environment AND l.key_hash = j.lock_hash AND l.job_id = j.id))
          FROM portaqor.job j WHERE id = $1
        """;

    /// <summary>An instance that starts can claim many such jobs at once. The first look is enough for most of them.</summary>
    private readonly SemaphoreSlim _claimed = new(1);

    private readonly JobDefinition[] _jobs = [.. registrations.Jobs.Values.Where(job => job.SingleKey is not null)];

    /// <summary>With the types that are switched off: an older instance can still run one of their jobs.</summary>
    private readonly JobDefinition[] _locked = [.. registrations.StoredJobs.Where(job => job.Exclusive is not null)];

    private readonly JobDefinition[] _disabled = [.. registrations.DisabledJobs.Values.Where(job => job.Exclusive is not null)];

    /// <summary>Of every site. For the sweep of a worker.</summary>
    /// <returns>How many jobs can go on now.</returns>
    public async Task<int> AdoptAllAsync(CancellationToken cancellationToken)
    {
        var adopted = await FreeDisabledAsync(_disabled, cancellationToken);
        // With only one check, its own query is already one round trip.
        var pending = _locked.Length + _jobs.Length <= 1 ? null : (await database.QueryAsync(
            UncheckedTypes, [DbValue.Of(_locked.Select(job => job.Name)), DbValue.Of(_jobs.Select(job => job.Name))],
            reader => (Type: reader.GetString(0), Lock: reader.GetBoolean(1)), cancellationToken)).ToHashSet();
        if (pending is { Count: 0 }) return adopted;

        // The locks first: the other look moves the time of a job that has to wait.
        foreach (var job in _locked)
        {
            if (pending is null || pending.Contains((job.Name, true))) adopted += await AdoptLocksAsync(job, cancellationToken);
        }

        foreach (var job in _jobs)
        {
            if (pending is null || pending.Contains((job.Name, false))) adopted += await AdoptAsync(job, null, cancellationToken);
        }

        return adopted;
    }

    /// <summary>Before a start on this site, which would otherwise not see the job of an older instance.</summary>
    public async Task<int> AdoptAsync(JobDefinition job, SiteRuntime? site, CancellationToken cancellationToken)
    {
        if (job.SingleKey is null) return 0;
        var (adopted, waited, after) = (0, false, Guid.Empty);
        while (true)
        {
            var found = await database.QueryAsync(
                Find,
                [
                    DbValue.Of(job.Name), DbValue.Of(job.OldestVersion), DbValue.Of(job.Version), DbValue.Of(site?.Environment.Name), DbValue.Of(site?.Name),
                    DbValue.Of(waited), DbValue.Of(after), DbValue.Of(Rows),
                ],
                reader => (Id: reader.GetGuid(0), Key: KeyOf(job, reader.GetInt32(1), reader.IsDBNull(2) ? [] : reader.GetFieldValue<byte[]>(2), job.SingleKeyOf), Waits: reader.GetBoolean(3)), cancellationToken);
            if (found.Count > 0) adopted += (await SaveAsync(found.ConvertAll(row => (row.Id, row.Key)), cancellationToken)).Count(row => row.IsChecked);
            if (found.Count < Rows) return adopted;
            (after, _, waited) = found[^1];
        }
    }

    /// <summary>Before other work takes a lock with this name: a job that an older instance runs can need it, and one that is switched off does not.</summary>
    public async Task AdoptLocksAsync(SiteRuntime site, string name, CancellationToken cancellationToken)
    {
        var jobs = _locked.Where(job => job.Exclusive!.Name == name).ToArray();
        if (jobs.Length == 0) return;
        await FreeDisabledAsync([.. _disabled.Where(job => job.Exclusive!.Name == name)], cancellationToken);
        if (await database.QueryAsync(
                HasUnlocked, [DbValue.Of(jobs.Select(job => job.Name)), DbValue.Of(site.Environment.Name)], reader => reader.GetBoolean(0), cancellationToken) is not [true]) return;
        foreach (var job in jobs) await AdoptLocksAsync(job, cancellationToken);
    }

    private async Task<int> FreeDisabledAsync(JobDefinition[] jobs, CancellationToken cancellationToken) =>
        jobs.Length == 0 ? 0 : (await database.QueryAsync(FreeDisabled, [DbValue.Of(jobs.Select(job => job.Name))], reader => reader.GetGuid(0), cancellationToken)).Count;

    private async Task<int> AdoptLocksAsync(JobDefinition job, CancellationToken cancellationToken)
    {
        var (adopted, waited, after) = (0, false, Guid.Empty);
        while (true)
        {
            var found = await database.QueryAsync(
                FindUnlocked, [DbValue.Of(job.Name), DbValue.Of(job.OldestVersion), DbValue.Of(job.Version), DbValue.Of(waited), DbValue.Of(after), DbValue.Of(Rows)],
                reader => (Id: reader.GetGuid(0), Hash: KeyOf(job, reader.GetInt32(1), reader.IsDBNull(2) ? [] : reader.GetFieldValue<byte[]>(2), input => job.LockOf(input)?.Hash), Waits: reader.GetBoolean(3)),
                cancellationToken);
            if (found.Count > 0)
            {
                adopted += (await database.QueryAsync(
                    AdoptLocks, [DbValue.Of(found.Select(row => row.Id)), DbValue.Bytes(found.Select(row => row.Hash)), DbValue.Of(job.Exclusive!.Name), DbValue.Of(job.SingleKey is not null)],
                    reader => reader.GetGuid(0), cancellationToken)).Count;
            }

            if (found.Count < Rows) return adopted;
            (after, _, waited) = found[^1];
        }
    }

    /// <summary>
    /// For a job that this instance has claimed. It looks at all of the site, because another one that nobody has looked at can run with the same key.
    /// </summary>
    /// <returns>False: other work has its key, so it must not run now.</returns>
    public async Task<bool> TryAdoptAsync(JobDefinition job, SiteRuntime site, Guid claimed, CancellationToken cancellationToken)
    {
        await _claimed.WaitAsync(cancellationToken);
        try
        {
            if (await IsCheckedAsync()) return true;
            if (job.Exclusive is not null) await AdoptLocksAsync(job, cancellationToken);
            await AdoptAsync(job, site, cancellationToken);
            return await IsCheckedAsync();
        }
        finally
        {
            _claimed.Release();
        }

        // A sweep or a start can have done it since the claim.
        async Task<bool> IsCheckedAsync() => await database.QueryAsync(
            IsChecked, [DbValue.Of(claimed), DbValue.Of(job.SingleKey is not null), DbValue.Of(job.Exclusive is not null)], reader => reader.GetBoolean(0), cancellationToken) is [true];
    }

    public void Dispose() => _claimed.Dispose();

    private async Task<List<(Guid Id, bool IsChecked)>> SaveAsync(List<(Guid Id, byte[]? Key)> jobs, CancellationToken cancellationToken)
    {
        var attempt = 1;
        while (true)
        {
            try
            {
                return await database.QueryAsync(
                    Adopt, [DbValue.Of(jobs.Select(job => job.Id)), DbValue.Bytes(jobs.Select(job => job.Key)), DbValue.Of(instance.Id)], reader => (reader.GetGuid(0), reader.GetBoolean(1)), cancellationToken);
            }
            catch (Exception exception) when (DatabaseErrors.IsSecondJob(exception) && attempt < 5)
            {
                // Another start got one of these keys at the same moment. Now the statement sees that job.
                attempt++;
            }
        }
    }

    /// <summary>An input that cannot be read has no key. The attempt says what is wrong with it.</summary>
    private byte[]? KeyOf(JobDefinition job, int version, byte[] input, Func<object, byte[]?> key)
    {
        try
        {
            return key(job.ReadStored(version, input, services));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
