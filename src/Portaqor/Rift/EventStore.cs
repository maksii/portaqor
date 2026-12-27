using Npgsql;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary>An event that was read and checked.</summary>
/// <remarks>
/// <c>Input</c>: Only the declared fields, as they are stored.<br/>
/// <c>ContactId</c>: For erasure. No permission check ever sees it.<br/>
/// <c>ContentHash</c>: Of everything that was signed. Null when the ID is part of what the credential proves.<br/>
/// <c>SignedMessage</c>: What tells a signed message apart from every other one of the caller. Null when the credential is no signature.
/// </remarks>
internal sealed record IncomingEvent(EventDefinition Definition, string Id, byte[] Input, Guid? ContactId = null, byte[]? ContentHash = null, string? SignedMessage = null);

/// <summary>
/// Stores an event together with its job, once for each event ID. Singleton.
/// </summary>
internal sealed class EventStore(WorkUnits units, IJobStarter jobs)
{
    // A row without an event name stands for a signed message: its ID column has the event that received it. Staff pages do not list it.
    private const string Receive = """
        INSERT INTO portaqor.incoming_event AS i (key_hash, environment, site, caller, event, event_id, contact_id, job_id, reference)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
        ON CONFLICT (key_hash) DO UPDATE SET duplicates = i.duplicates + CASE WHEN i.job_id = excluded.job_id THEN 0 ELSE 1 END
        RETURNING reference, job_id = $8, event_id
        """;

    // Only when the row before belongs to this call, or when the row is there and only counts the repetition.
    private const string ReceiveNext = """
        INSERT INTO portaqor.incoming_event AS i (key_hash, environment, site, caller, event, event_id, contact_id, job_id, reference)
        SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9
         WHERE EXISTS (SELECT 1 FROM portaqor.incoming_event WHERE key_hash = $10 AND job_id = $8)
            OR EXISTS (SELECT 1 FROM portaqor.incoming_event WHERE key_hash = $1)
        ON CONFLICT (key_hash) DO UPDATE SET duplicates = i.duplicates + CASE WHEN i.job_id = excluded.job_id THEN 0 ELSE 1 END
        RETURNING reference, job_id = $8, event_id
        """;

    // The same event signed again, for example with a new time: what was remembered of this call then belongs to the job that exists.
    private const string Join = """
        UPDATE portaqor.incoming_event c SET job_id = e.job_id, reference = e.reference
          FROM portaqor.incoming_event e
         WHERE c.key_hash = $1 AND c.job_id = $2 AND e.key_hash = $3 AND e.job_id <> $2
        """;

    /// <returns>
    /// The reference of the first call with this event, whether this was the first, and the name of another event of the caller that already
    /// received this signed message.
    /// </returns>
    public async Task<(string Reference, bool IsNew, string? TakenBy)> StoreAsync(
        CallerDefinition caller, IncomingEvent received, string reference, CancellationToken cancellationToken)
    {
        var definition = received.Definition;
        var site = caller.Sites[0];
        var environment = site.Environment.Name;
        var job = Guid.CreateVersion7();
        var result = (Reference: reference, IsNew: false, TakenBy: (string?)null);
        var work = units.Begin();

        // Each row is added only when the one before is new: the signed message, then the content, then the event.
        var rows = new List<(byte[] Hash, string Event, string Id)>(3);
        // Over all events of the caller, because no usual signature covers the address.
        if (received.SignedMessage is { } message) rows.Add((KeyHash.Of(environment, caller.Name, "", message), "", definition.Name));
        if (received.ContentHash is { } content)
        {
            var text = $"body:{Convert.ToHexStringLower(content)}";
            // Without an event name, like the signed message: it only remembers, and staff would else count one delivery twice.
            rows.Add((Key(text), "", text));
        }

        var key = Key(received.Id);
        rows.Add((key, definition.Name, received.Id));
        for (var index = 0; index < rows.Count; index++)
        {
            var (hash, name, id) = rows[index];
            NpgsqlParameter[] row =
            [
                DbValue.Bytes(hash), DbValue.Of(environment), DbValue.Of(site.Name), DbValue.Of(caller.Name), DbValue.Of(name), DbValue.Of(id),
                DbValue.Of(received.ContactId), DbValue.Of(job), DbValue.Of(reference),
            ];
            if (index == 0) work.Add(WorkPhase.RequestKey, Receive, row, received.SignedMessage is null ? ReadAsync : ReadMessageAsync);
            else work.Add(WorkPhase.RequestKey, ReceiveNext, [.. row, DbValue.Bytes(rows[index - 1].Hash)], ReadAsync);
        }

        // From the event backwards, so that each row finds the job in the one after it.
        for (var index = rows.Count - 2; index >= 0; index--)
            work.Add(WorkPhase.RequestKey, Join, [DbValue.Bytes(rows[index].Hash), DbValue.Of(job), DbValue.Bytes(rows[index + 1].Hash)]);

        jobs.Add(work, new JobStart
        {
            Id = job,
            Type = definition.JobType,
            Version = definition.JobVersion,
            MaxFailures = definition.MaxFailures,
            Sites = caller.Sites,
            Originator = new Originator(OriginatorKind.System, Name: caller.Name),
            Reference = reference,
            TraceId = System.Diagnostics.Activity.Current?.TraceId.ToHexString(),
            Input = received.Input,
            EventId = received.Id,
            EventJob = definition.Starts,
            EventKeyHash = key,
        });
        // All statements know their own job, so they can be sent again after a lost answer.
        work.VerifyWith(static (_, _) => Task.FromResult(false));
        await work.CommitAsync(cancellationToken);
        return result;

        byte[] Key(string id) => KeyHash.Of(environment, caller.Name, definition.Name, id);

        async Task ReadAsync(System.Data.Common.DbDataReader reader, CancellationToken token)
        {
            if (await reader.ReadAsync(token)) result = (reader.GetString(0), reader.GetBoolean(1), result.TakenBy);
        }

        async Task ReadMessageAsync(System.Data.Common.DbDataReader reader, CancellationToken token)
        {
            if (!await reader.ReadAsync(token)) return;
            var first = reader.GetString(2);
            result = (reader.GetString(0), reader.GetBoolean(1), first == definition.Name ? null : first);
        }
    }
}
