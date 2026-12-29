using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Traverse;

/// <summary>
/// Runs what a job type registers for the end of its jobs. The trigger <c>job_end</c> queues it in the transaction of each end, so it has the same
/// guarantees as every other job. It also runs for a type that is switched off, so that what such a job began is cleaned up.
/// </summary>
internal sealed class EndedWork(Registrations registrations, IDatabase database, IServiceProvider services) : IWorkSource
{
    private const string Load = """
        SELECT s.id, s.job_version, CASE WHEN $4 THEN s.input END, s.originator_kind, s.contact_id, s.originator_name, s.record_table, s.record_id,
               (SELECT t.detail->'failure'->>'reason' FROM portaqor.job_timeline t
                 WHERE t.job_id = s.id AND t.kind = $2 AND t.attempt = $3 ORDER BY t.seq DESC LIMIT 1)
          FROM portaqor.job e JOIN portaqor.job s ON s.id = e.ends AND s.environment = e.environment AND s.site = e.site
         WHERE e.id = $1 AND s.input IS NOT NULL
        """;

    public IReadOnlyList<WorkType> Types { get; } =
    [
        .. registrations.StoredJobs.Where(job => job.HasEndWork).Select(job => new WorkType
        {
            Name = WorkNames.Ended(job.Name),
            Kind = CallKind.Ended,
            TimeLimit = TimeSpan.FromMinutes(10),
            RunAsync = (attempt, cancellationToken) => RunAsync(job, attempt, database, services, cancellationToken),
        }),
    ];

    private static async Task<WorkResult> RunAsync(JobDefinition job, WorkAttempt attempt, IDatabase database, IServiceProvider services, CancellationToken cancellationToken)
    {
        var call = attempt.Call;
        var how = JsonSerializer.Deserialize<StoredEnd>(attempt.Input.Span, PortaqorJson.Plain)!;
        List<(Guid Id, int Version, byte[]? Input, Originator By, RowReference? Record, string? Reason)> found;
        Dictionary<string, byte[]?> steps;
        using (call.Timings.Measure(CallPart.Database))
        {
            found = await database.QueryAsync<(Guid, int, byte[]?, Originator, RowReference?, string?)>(
                Load, [DbValue.Of(call.Run.JobId), DbValue.Of(how.State), DbValue.Of(how.Attempt), DbValue.Of(job.OnEnded is not null)],
                reader => (reader.GetGuid(0), reader.GetInt32(1), reader.Get<byte[]>(2), StoredJob.ReadOriginator(reader, 3),
                    reader.IsDBNull(6) || reader.IsDBNull(7) ? null : new RowReference(reader.GetString(6), reader.GetGuid(7)), reader.Get<string>(8)), cancellationToken);
            if (found.Count != 1) throw new PermanentJobException("The data of the ended job does not exist any more.");
            // A starter notice needs only the address, record and outcome, even when the job has megabytes of step results.
            steps = job.OnEnded is null ? [] : (await database.QueryAsync(
                    "SELECT name, result FROM portaqor.job_step WHERE job_id = $1 AND attempt <= $2", [DbValue.Of(found[0].Id), DbValue.Of(how.Attempt)],
                    reader => (Name: reader.GetString(0), Result: reader.Get<byte[]>(1)), cancellationToken))
                .ToDictionary(step => step.Name, step => step.Result, StringComparer.Ordinal);
        }

        var ended = found[0];
        if (job.NotifiesStarter && ended.By is { Kind: OriginatorKind.Contact, ContactId: { } starter })
        {
            // A step, so that a failure of the handler below does not tell it again.
            await call.Run.StepAsync(
                "portaqor/notice",
                async (_, token) =>
                {
                    await call.Live.SendToContactAsync(JobEnded.MessageName, starter, new JobEnded(ended.Id, job.Name, how.State, how.Code, ended.Reason, ended.Record), token);
                    return None.Value;
                },
                cancellationToken);
        }

        if (job.OnEnded is not { } handler) return WorkResult.Done;
        var context = new EndedJobContext(call, new EndedJobInfo(ended.Id, End(how.State), how.Code, ended.Reason, ended.By, steps));
        await handler(context, job.ReadStored(ended.Version, ended.Input!, services), cancellationToken);
        return WorkResult.Done;
    }

    private static JobEnd End(string state) => state switch
    {
        "succeeded" => JobEnd.Succeeded,
        "partly_succeeded" => JobEnd.PartlySucceeded,
        "failed" => JobEnd.Failed,
        "cancelled" => JobEnd.Cancelled,
        "denied" => JobEnd.Denied,
        _ => throw new InvalidOperationException($"'{state}' is no end."),
    };

    /// <summary>Written by the trigger: how the job ended this time. Staff can start a failed one again, and then it ends once more.</summary>
    private sealed record StoredEnd(string State, string? Code, int Attempt);
}
