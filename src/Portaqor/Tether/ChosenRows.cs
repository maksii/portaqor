using Npgsql;
using Portaqor.Calls;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Tether;

/// <summary>
/// Creates rows whose ID the handler chose. A row that exists already counts as created when it is from the same job. Singleton.
/// </summary>
/// <remarks>
/// Dataverse cannot say which job a row is from: any column that would tell can be written by others. So the job claims the ID in PostgreSQL before
/// it sends the row, and only while Dataverse has no such row. The claim is stored at once and not with the step, because it has to outlive a worker
/// that is lost between the two.
/// </remarks>
internal sealed class ChosenRows(DataverseWriter writer)
{
    /// <summary>
    /// $1 environment, $2 table, $3 all IDs, $4 job, $5 the IDs without a row. Returns the IDs that the job had claimed before, and then those that it
    /// has now. An unfinished job keeps its claim. That of a finished one is free, or a create without an answer would block the ID until the job is removed.
    /// As NOT EXISTS the question about the job could read the whole table.
    /// </summary>
    public const string Claim = """
        WITH held AS (
            SELECT row_id FROM portaqor.created_row WHERE environment = $1 AND row_table = $2 AND row_id = ANY ($3) AND job_id = $4
        ), claimed AS (
            INSERT INTO portaqor.created_row AS c (environment, row_table, row_id, job_id)
            SELECT $1, $2, id, $4 FROM unnest($5::uuid[]) id ORDER BY id
                ON CONFLICT (environment, row_table, row_id) DO UPDATE SET job_id = excluded.job_id, claimed_at = now()
             WHERE c.job_id = excluded.job_id OR (SELECT j.finished_at FROM portaqor.job j WHERE j.id = c.job_id) IS NOT NULL
         RETURNING row_id
        )
        SELECT row_id, true FROM held UNION ALL SELECT row_id, false FROM claimed
        """;

    /// <summary>$1 environment, $2 table, $3 IDs, $4 job.</summary>
    public const string Release = "DELETE FROM portaqor.created_row WHERE environment = $1 AND row_table = $2 AND row_id = ANY ($3) AND job_id = $4";

    /// <param name="call">The call that creates. Outside a job nothing can be from the same job, so every row that exists is a conflict.</param>
    /// <param name="table">The table.</param>
    /// <param name="ids">The chosen IDs.</param>
    /// <param name="create">Sends the rows with these indexes, and returns null or an error for each.</param>
    /// <param name="cancellationToken">Ends the requests.</param>
    /// <returns>Null for a row that is there, else its error, in the same order.</returns>
    public async Task<PortaqorException?[]> CreateAsync(
        CallState call, string table, IReadOnlyList<Guid> ids, Func<IReadOnlyList<int>, Task<IReadOnlyList<PortaqorException?>>> create, CancellationToken cancellationToken)
    {
        if (ids.Contains(Guid.Empty)) throw new ArgumentException("The ID of a new row cannot be empty.", nameof(ids));
        if (ids.Count > 1 && ids.Distinct().Count() != ids.Count) throw new ArgumentException("Every new row needs an ID of its own.", nameof(ids));
        call.Effects.ThrowIfReadOnly("creation of rows");
        await call.Gate.PassAsync(cancellationToken);
        var errors = new PortaqorException?[ids.Count];
        if (ids.Count == 0) return errors;

        var sender = DataverseSender.For(call);
        var info = await writer.FindTableAsync(sender.Environment, table, cancellationToken);
        table = info.Name;
        var existing = await writer.ExistingAsync(sender, info, ids, cancellationToken);
        var (held, own) = await ClaimAsync(call, table, ids, existing, cancellationToken);
        var send = RowsToSend(ids, existing, held, own, errors);
        if (send.Count == 0) return errors;
        var results = await create(send);
        for (var i = 0; i < send.Count; i++) errors[send[i]] = results[i];

        // The request of an earlier attempt can have arrived meanwhile. An alternate key gives the same error, so only the ID decides.
        var late = send.Where(i => held.Contains(ids[i]) && errors[i]?.InnerException is DataverseException cause && DataverseProblem.IsDuplicate(cause.Code)).ToList();
        if (late.Count > 0)
        {
            var arrived = await writer.ExistingAsync(sender, info, [.. late.Select(i => ids[i])], cancellationToken);
            foreach (var i in late.Where(i => arrived.Contains(ids[i]))) errors[i] = null;
        }

        // Dataverse did not take the row, perhaps because somebody else was faster. The next attempt must not take a row with this ID for its own.
        Guid[] refused = [.. send.Where(i => !held.Contains(ids[i]) && errors[i]?.InnerException is DataverseException { MayBeDone: false }).Select(i => ids[i])];
        if (call.Lease is { } lease && refused.Length > 0)
            await call.SaveNowAsync(work => work.Add(WorkPhase.Write, Release, Parameters(call, table, refused, lease)), CancellationToken.None);
        return errors;
    }

    private static List<int> RowsToSend(IReadOnlyList<Guid> ids, HashSet<Guid> existing, HashSet<Guid> held, HashSet<Guid> own, PortaqorException?[] errors)
    {
        var send = new List<int>();
        for (var i = 0; i < errors.Length; i++)
        {
            var id = ids[i];
            if (existing.Contains(id))
            {
                if (!held.Contains(id)) errors[i] = Taken();
            }
            else if (own.Contains(id)) send.Add(i);
            else errors[i] = Taken();
        }

        return send;
    }

    /// <summary>The IDs that the job had claimed before, and those without a row that it may use now.</summary>
    private static async Task<(HashSet<Guid> Held, HashSet<Guid> Own)> ClaimAsync(
        CallState call, string table, IReadOnlyList<Guid> ids, HashSet<Guid> existing, CancellationToken cancellationToken)
    {
        if (call.Lease is not { } lease) return ([], [.. ids]);
        HashSet<Guid> held = [], own = [];
        Guid[] free = [.. ids.Where(id => !existing.Contains(id))];
        await call.SaveNowAsync(
            work => work.Add(WorkPhase.Write, Claim, [.. Parameters(call, table, [.. ids], lease), DbValue.Of(free)], async (reader, token) =>
            {
                (held, own) = ([], []);
                while (await reader.ReadAsync(token)) (reader.GetBoolean(1) ? held : own).Add(reader.GetGuid(0));
            }),
            cancellationToken);
        return (held, own);
    }

    private static NpgsqlParameter[] Parameters(CallState call, string table, Guid[] ids, JobLease lease) =>
        [DbValue.Of(call.Site.Environment.Name), DbValue.Of(table), DbValue.Of(ids), DbValue.Of(lease.JobId)];

    /// <summary>Whose row it is stays unsaid.</summary>
    private static PortaqorException Taken() => new(ErrorCode.Conflict, "The chosen ID of a new row is taken by something that is not from this job.");
}
