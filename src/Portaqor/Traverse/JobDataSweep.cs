using Npgsql;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Empties ended jobs whose type does not keep its data: what people entered, what the handler answered, and what it wrote and logged about both. The job itself
/// stays with its state, times and reference until <see cref="TableRetention"/> deletes it. A type that is switched off keeps its data no longer than others.
/// </summary>
internal sealed class JobDataSweep(IDatabase database, Registrations registrations) : IRetentionTask
{
    /// <summary>A job can have many steps and inputs, so fewer than elsewhere.</summary>
    public const int Rows = 200;

    /// <summary>
    /// $1 job types, $2 how long each keeps its data, $3 the same after a failure, $4 environments, $5 the most jobs. The locks of the rows make a retry
    /// wait, and it then finds that there is nothing to retry with.
    /// </summary>
    public const string Statement = """
        WITH due AS MATERIALIZED (
            SELECT j.id
              FROM unnest($1::text[], $2::interval[], $3::interval[]) AS kept (job_type, after, after_failure)
             CROSS JOIN LATERAL (
                SELECT id FROM portaqor.job
                 WHERE job_type = kept.job_type AND finished_at < now() - kept.after AND discarded_at IS NULL AND finished_at IS NOT NULL
                   AND (state <> 'failed' OR finished_at < now() - kept.after_failure) AND environment = ANY ($4)
                   -- What works on the end of the job still needs its input and steps.
                   AND NOT EXISTS (SELECT 1 FROM portaqor.job e WHERE e.ends = job.id AND e.finished_at IS NULL)
                 ORDER BY finished_at LIMIT $5 FOR NO KEY UPDATE SKIP LOCKED) j
             LIMIT $5
        ), steps AS (
            DELETE FROM portaqor.job_step WHERE job_id = ANY (ARRAY(SELECT id FROM due))
        ), inputs AS (
            DELETE FROM portaqor.job_input WHERE job_id = ANY (ARRAY(SELECT id FROM due))
        ), lines AS (
            UPDATE portaqor.job_timeline SET detail = detail - ARRAY['message', 'error', 'fields', 'failure'] - CASE kind WHEN 'denied' THEN 'reason' ELSE '' END
             WHERE job_id = ANY (ARRAY(SELECT id FROM due)) AND (detail ?| ARRAY['message', 'error', 'fields', 'failure'] OR kind = 'denied' AND detail ? 'reason')
        ), logs AS (
            DELETE FROM portaqor.log_entry WHERE job_id = ANY (ARRAY(SELECT id FROM due))
        )
        UPDATE portaqor.job
           SET input = NULL, result = NULL, progress = NULL, step = NULL, item_failures = NULL, discarded_at = now(),
               context = jsonb_set(context, '{information}', '{}', false)
         WHERE id = ANY (ARRAY(SELECT id FROM due))
        """;

    private readonly (string Name, JobDataAge Age)[] _types =
        [.. registrations.StoredJobs.Where(job => job.Discards is not null)
            .SelectMany(job => job.HasEndWork ? new[] { job.Name, WorkNames.Ended(job.Name) } : [job.Name], (job, name) => (name, job.Discards!.Value))];

    private readonly string[] _environments = [.. registrations.StoredJobs.SelectMany(job => job.Sites).Select(site => site.Environment.Name).Distinct()];

    public string Name => "data of ended jobs";

    public int Lock => 28;

    public TimeSpan Every => TimeSpan.FromSeconds(10);

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (_types.Length == 0) return false;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                AdvisoryLocks.Elect(Lock),
                new NpgsqlBatchCommand(Statement)
                {
                    Parameters =
                    {
                        new NpgsqlParameter<string[]> { TypedValue = [.. _types.Select(type => type.Name)] },
                        new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. _types.Select(type => type.Age.After)] },
                        new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. _types.Select(type => type.Age.AfterFailure)] },
                        new NpgsqlParameter<string[]> { TypedValue = _environments },
                        new NpgsqlParameter<int> { TypedValue = Rows },
                    },
                },
            },
        };
        var isElected = (bool)(await batch.ExecuteScalarAsync(cancellationToken))!;
        return isElected && batch.BatchCommands[1].RecordsAffected == Rows;
    }
}
