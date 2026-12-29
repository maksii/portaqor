using Npgsql;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>What the followers of a scope see of a job. Its input, result, step, messages and progress data are never read here.</summary>
/// <remarks><c>StartedBy</c>: Null when a system or a visitor started it.</remarks>
internal sealed record ShownJob(Guid Id, string State, int Revision, short? Percent, Guid? StartedBy);

/// <summary>
/// Jobs with <c>ShownOn</c>. The trigger <c>job_shown</c> tells their changes. This class gives a new job its topics, reads the list that a page starts with, and
/// tells when a worker is gone and no other one is left to take its job over. Singleton, safe for concurrent use.
/// </summary>
internal sealed class ShownJobs(IDatabase database, IChangeSignal signal, Registrations registrations) : IRetentionTask, IDisposable
{
    /// <summary>Jobs of one type that a page gets for one key.</summary>
    public const int Most = 50;

    private const int Rows = 200;

    private const string Show = "UPDATE portaqor.job SET shown_on = $2 WHERE id = $1 AND shown_on IS NULL AND finished_at IS NULL";

    /// <summary>$1 topics, $2 the records in their keys, $3 the most jobs per topic. A job whose worker is gone does not run, whoever finds that out.</summary>
    private const string List = """
        SELECT t.topic, j.id, j.state, j.revision, j.percent, j.contact_id
          FROM unnest($1::text[], $2::uuid[], $3::int[]) AS t (topic, record, maximum)
         CROSS JOIN LATERAL (
            SELECT id, state, revision, percent, contact_id FROM portaqor.job
             WHERE record_id = t.record AND t.topic = ANY (shown_on) AND finished_at IS NULL AND (state <> 'running' OR lease_until > now())
             ORDER BY id DESC LIMIT t.maximum) j
         ORDER BY t.topic, j.id
        """;

    /// <summary>
    /// $1 the most jobs. Workers look every 5 seconds, so within 10 seconds one of them has taken the job over if there is any. After an outage of the database the same
    /// worker can also come back.
    /// </summary>
    private const string TellLost = """
        UPDATE portaqor.job SET shown_lost = CASE WHEN lease_until < now() THEN lease_until END
         WHERE id = ANY (ARRAY(
            SELECT id FROM portaqor.job
             WHERE state = 'running' AND shown_on IS NOT NULL
               AND CASE WHEN lease_until < now() THEN lease_until < now() - interval '10 seconds' AND shown_lost IS DISTINCT FROM lease_until ELSE shown_lost IS NOT NULL END
             LIMIT $1 FOR NO KEY UPDATE SKIP LOCKED))
        """;

    private readonly bool _isUsed = registrations.Jobs.Values.Any(job => job.ShownOn.Count > 0);
    private readonly Dictionary<(string Scope, string Job), int> _limits = registrations.Jobs.Values.SelectMany(job => job.ShownOn)
        .Where(scope => scope.Shown!.ListLimit != Most).ToDictionary(scope => (scope.Name, scope.Shown!.Job), scope => scope.Shown!.ListLimit);

    // As for the missed events: after a restart every page comes back within seconds.
    private readonly SemaphoreSlim _places = new(4);

    public string Name => "shown jobs";

    public int Lock => 30;

    public TimeSpan Every => TimeSpan.FromSeconds(5);

    /// <summary>After the statement that stores the job, in the same unit of work. Nothing when the job is shown nowhere, or was not stored.</summary>
    public static void Add(UnitOfWork work, JobDefinition? job, SiteRuntime site, Guid id, RowReference? record)
    {
        if (job is null || record is not { } row) return;
        string[] topics = [.. job.ShownOn.Where(scope => scope.IsOn(site)).Select(scope => Topics.Shown(site, scope, row.Id))];
        if (topics.Length == 0) return;
        work.Add(WorkPhase.Write, Show, [DbValue.Of(id), new NpgsqlParameter<string[]> { TypedValue = topics }]);
        work.Ring(Hints.Event);
    }

    /// <summary>The unfinished jobs of each topic from <see cref="Topics.Shown"/>, oldest first. Without a database it throws <see cref="ErrorCode.Unavailable"/>.</summary>
    public async Task<ILookup<string, ShownJob>> ListAsync(IReadOnlyCollection<string> topics, CancellationToken cancellationToken)
    {
        await _places.WaitAsync(cancellationToken);
        try
        {
            string[] addresses = topics as string[] ?? [.. topics];
            var records = new Guid[addresses.Length];
            var limits = new int[addresses.Length];
            Span<Range> fields = stackalloc Range[6];
            for (var i = 0; i < addresses.Length; i++)
            {
                var address = addresses[i].AsSpan();
                var parts = fields[..address.Split(fields, '/')];
                records[i] = Guid.Parse(address[parts[4]]);
                limits[i] = _limits.Count == 0 ? Most : _limits.GetValueOrDefault((address[parts[3]].ToString(), address[parts[5]].ToString()), Most);
            }

            var rows = await database.QueryAsync(
                List,
                [
                    new NpgsqlParameter<string[]> { TypedValue = addresses }, new NpgsqlParameter<Guid[]> { TypedValue = records },
                    new NpgsqlParameter<int[]> { TypedValue = limits },
                ],
                reader => (Topic: reader.GetString(0), Job: new ShownJob(
                    reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt16(4), reader.IsDBNull(5) ? null : reader.GetGuid(5))),
                cancellationToken);
            return rows.ToLookup(row => row.Topic, row => row.Job, StringComparer.Ordinal);
        }
        finally
        {
            _places.Release();
        }
    }

    public async Task<bool> RunBatchAsync(CancellationToken cancellationToken)
    {
        if (!_isUsed) return false;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands = { AdvisoryLocks.Elect(Lock), new NpgsqlBatchCommand(TellLost) { Parameters = { new NpgsqlParameter<int> { TypedValue = Rows } } } },
        };
        var isElected = (bool)(await batch.ExecuteScalarAsync(cancellationToken))!;
        var told = batch.BatchCommands[1].RecordsAffected;
        if (told > 0) signal.Ring(Hints.Event);
        return isElected && told == Rows;
    }

    public void Dispose() => _places.Dispose();
}
