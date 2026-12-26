using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Scry;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>A job that ended without an attempt of its own: cancelled while it waited, too late an input, or its last worker lost.</summary>
internal sealed record EndedJob(
    Guid Id, string State, string Environment, string Site, string Type, Originator Originator, RowReference? Record, string Reference)
{
    public const string Columns = "id, state, environment, site, job_type, originator_kind, contact_id, originator_name, record_table, record_id, reference";

    public static EndedJob Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), StoredJob.ReadOriginator(reader, 5),
        reader.Get<string>(8) is { } table ? new RowReference(table, reader.GetGuid(9)) : null,
        reader.GetString(10));

    /// <summary>
    /// The audit entries for the end of jobs that no attempt writes, for a CTE <c>j</c> that has ended them. A <c>WHERE</c> follows. The statement that
    /// ends a job writes its entry itself, so that a lost answer or a process that dies can neither lose nor double it. The label is that of
    /// <see cref="WorkCatalog.Label"/>, the ID a UUIDv7, by which the audit is sorted.
    /// </summary>
    public const string Audit = """
        INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, originator_name, operation, record_table,
            record_id, roles, reference, job_id, due_at, outcome, outcome_at)
        SELECT encode(set_bit(set_bit(overlay(uuid_send(gen_random_uuid())
                   PLACING substring(int8send(floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint) FROM 3) FROM 1 FOR 6), 52, 1), 53, 1), 'hex')::uuid,
               environment, site, originator_kind, contact_id, originator_name,
               CASE WHEN strpos(job_type, ':') > 0 THEN job_type ELSE 'job ' || job_type END,
               record_table, record_id, ARRAY[]::text[], reference, id, now(), state, clock_timestamp()
          FROM j
        """;

    /// <summary>
    /// After a lost answer: the job, when this attempt ended it as cancelled, else nothing. The statements that were read may not have said so.
    /// </summary>
    public static async Task ReadCancelledAsync(NpgsqlConnection connection, JobLease lease, List<EndedJob> jobs, CancellationToken cancellationToken)
    {
        // A sweep that was faster writes another kind of entry, and writes the audit of the end itself.
        await using var command = new NpgsqlCommand(
            $"""
             SELECT {Columns} FROM portaqor.job
              WHERE id = $1 AND state = 'cancelled'
                AND EXISTS (SELECT 1 FROM portaqor.job_timeline t WHERE t.job_id = $1 AND t.attempt = $2 AND t.kind = 'cancelled')
             """, connection)
        {
            Parameters = { DbValue.Of(lease.JobId), DbValue.Of(lease.Attempt) },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await ReadInto(jobs)(reader, cancellationToken);
    }

    /// <summary>For <see cref="UnitOfWork.Add"/>, which may read twice.</summary>
    public static Func<DbDataReader, CancellationToken, Task> ReadInto(List<EndedJob> jobs) => async (reader, cancellationToken) =>
    {
        jobs.Clear();
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read((NpgsqlDataReader)reader));
    };
}

/// <summary>Logs the end of jobs that no attempt logs. The statement that ended them has written their audit entries.</summary>
internal sealed partial class EndedJobLog(ILogger<EndedJobLog> logger)
{
    public void Write(IReadOnlyList<EndedJob> jobs)
    {
        foreach (var job in jobs)
        {
            var originator = OriginatorText.Of(job.Originator);
            LogEnded(logger, job.Type, job.Id, job.State, job.Environment, job.Site, originator, job.Reference);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Type} {JobId} ended as {State} between two attempts. Environment {Environment}, site {Site}, {Originator}, reference {Reference}.")]
    private static partial void LogEnded(
        ILogger logger, string type, Guid jobId, string state, string environment, string site, string originator, string reference);
}
