using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>A new row, or new values for one. <c>IsChosen</c>: The handler made the ID, so a row with it can also be from somebody else.</summary>
internal readonly record struct RowToWrite(Guid Id, IReadOnlyDictionary<string, object?> Values, bool IsChosen = false);

/// <summary>
/// Sends writes. A write whose answer was lost is never sent again. A create can be verified instead, because Portaqor makes the IDs. Who may write
/// what was decided before. Singleton, safe for concurrent use.
/// </summary>
internal sealed class DataverseWriter(DataverseClient client, DataverseReader reader, QueryCompiler compiler, ValueWriter bodies, ITableCatalog catalog)
{
    /// <summary>Rows of one bulk message. Microsoft recommends to start with this number.</summary>
    private const int RowsInMessage = 100;

    /// <summary>Bulk messages at the same time for one call. The budget can allow less.</summary>
    private const int ParallelMessages = 4;

    /// <summary>Tables that have refused the bulk messages themselves.</summary>
    private readonly ConcurrentDictionary<(EnvironmentRuntime, string Table), bool> _withoutBulk = new();

    private enum Bulk
    {
        Create,
        Update,
    }

    /// <summary>The table for a write. Virtual tables have no versions and are refused.</summary>
    public async ValueTask<TableInfo> FindTableAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken)
    {
        var found = await catalog.FindAsync(environment, table, cancellationToken) ?? throw new InvalidOperationException($"Dataverse '{environment.Name}' has no table '{table}'.");
        return found.IsVirtual ? throw new InvalidOperationException($"'{table}' is a virtual table and cannot be written.") : found;
    }

    /// <summary>Changes a row, if it still has <paramref name="version"/>.</summary>
    /// <param name="sender">Who sends.</param>
    /// <param name="table">Table of the row.</param>
    /// <param name="row">ID and new values.</param>
    /// <param name="version">Version, or <see cref="DataverseRequest.AnyVersion"/>.</param>
    /// <param name="returned">Columns to return with the new version. Null: none.</param>
    /// <param name="cancellationToken">Ends the request.</param>
    public async Task<Row?> UpdateAsync(DataverseSender sender, string table, RowToWrite row, string version, RowShape? returned, CancellationToken cancellationToken)
    {
        var info = await FindTableAsync(sender.Environment, table, cancellationToken);
        var body = await bodies.WriteAsync(sender.Environment, info, row.Values, null, cancellationToken);
        var select = returned is null ? "" : $"&$select={(returned.Select is { Length: > 0 } some ? some : info.PrimaryKey)}";
        var request = DataverseRequest.Patch($"{Address(info, row.Id)}{Tag(sender)}{select}", table, body, version) with
        {
            Effect = "update of a row",
            Prefer = returned is null ? null : $"return=representation,{DataverseRequest.Annotations}",
        };
        using var answer = await client.SendAsync(sender, request, cancellationToken);
        return returned is not null && answer.Json is { ValueKind: JsonValueKind.Object } json ? returned.ReadOne(json) : null;
    }

    public async Task CreateAsync(DataverseSender sender, string table, RowToWrite row, CancellationToken cancellationToken)
    {
        var info = await FindTableAsync(sender.Environment, table, cancellationToken);
        var request = Creation(sender, info, await bodies.WriteAsync(sender.Environment, info, row.Values, row.Id, cancellationToken));
        try
        {
            using var answer = await client.SendAsync(sender, request, cancellationToken);
        }
        catch (PortaqorException exception) when (IsUnknown(exception))
        {
            if (await ExistsAsync(sender, table, row.Id, cancellationToken) is not true) throw;
        }
    }

    /// <summary>
    /// Whether a row exists, after a write without an answer. Null when nobody can say. It is asked as the application: the user of a contact may not
    /// see the row although it is there.
    /// </summary>
    public async Task<bool?> ExistsAsync(DataverseSender sender, string table, Guid id, CancellationToken cancellationToken) =>
        (await FindAsync(sender, await FindTableAsync(sender.Environment, table, cancellationToken), [id], cancellationToken))?.Contains(id);

    /// <summary>Which of these rows exist, asked as in <see cref="ExistsAsync"/>. Throws when nobody can say.</summary>
    public async Task<HashSet<Guid>> ExistingAsync(DataverseSender sender, TableInfo table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ids.Count == 0) return [];
        if (ids.Count <= RowsInMessage) return await ReadExistingAsync(sender, table, ids, cancellationToken);

        var found = new HashSet<Guid>();
        await Parallel.ForEachAsync(ids.Chunk(RowsInMessage), new ParallelOptions { MaxDegreeOfParallelism = ParallelMessages, CancellationToken = cancellationToken }, async (some, token) =>
        {
            var existing = await ReadExistingAsync(sender, table, some, token);
            lock (found) found.UnionWith(existing);
        });
        return found;
    }

    public async Task DeleteAsync(DataverseSender sender, string table, Guid id, string version, CancellationToken cancellationToken)
    {
        var info = await FindTableAsync(sender.Environment, table, cancellationToken);
        var request = DataverseRequest.Delete($"{Address(info, id)}{Tag(sender)}", table, version) with { Effect = "deletion of a row" };
        try
        {
            using var answer = await client.SendAsync(sender, request, cancellationToken);
        }
        catch (PortaqorException exception) when (IsUnknown(exception))
        {
            // It is not sent again: the row can be gone, and that is what was asked for.
            if (await ExistsAsync(sender, table, id, cancellationToken) is not false) throw;
        }
    }

    /// <summary>Links two rows over a many-to-many relationship. A link that exists already is no error.</summary>
    public async Task LinkAsync(DataverseSender sender, RowReference row, string relationship, RowReference other, CancellationToken cancellationToken)
    {
        var (link, target) = await FindLinkAsync(sender.Environment, row, relationship, other, cancellationToken);
        // Only here Dataverse wants a full address.
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["@odata.id"] = new Uri(sender.Environment.Url, $"{DataverseClient.ApiPath}{target}").AbsoluteUri });
        var request = DataverseRequest.Post($"{link}/$ref{Tag(sender)}", row.Table, body) with { Effect = "link between rows" };
        try
        {
            using var answer = await client.SendAsync(sender, request, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException cause && DataverseProblem.IsDuplicate(cause.Code))
        {
            // The link already exists. Other precondition failures still have to reach the caller.
        }
    }

    /// <summary>Removes the link between two rows. One that does not exist is no error, also when the other row is gone.</summary>
    public async Task UnlinkAsync(DataverseSender sender, RowReference row, string relationship, RowReference other, CancellationToken cancellationToken)
    {
        var (link, _) = await FindLinkAsync(sender.Environment, row, relationship, other, cancellationToken);
        var request = DataverseRequest.Delete($"{link}({other.Id:D})/$ref{Tag(sender)}", row.Table, DataverseRequest.AnyVersion) with { Effect = "removal of a link" };
        try
        {
            using var answer = await client.SendAsync(sender, request, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { Code: DataverseProblem.NotFound })
        {
            // The answer names a row and not the link, and a user who may not see a row can get it too. So the application looks.
            if (await IsLinkedAsync(sender, row, relationship, other, cancellationToken) is not false) throw;
        }
    }

    /// <summary>Creates rows with bulk messages.</summary>
    /// <returns>Null for a created row, else its error, in the same order.</returns>
    public Task<PortaqorException?[]> CreateManyAsync(DataverseSender sender, string table, IReadOnlyList<RowToWrite> rows, CancellationToken cancellationToken) =>
        WriteManyAsync(sender, table, rows, Bulk.Create, cancellationToken);

    /// <summary>Updates rows with bulk messages, as the application user. Rows are never created. A row can be named several times.</summary>
    /// <returns>As for <see cref="CreateManyAsync"/>.</returns>
    public async Task<PortaqorException?[]> UpdateManyAsync(DataverseSender sender, string table, IReadOnlyList<RowToWrite> rows, CancellationToken cancellationToken)
    {
        if (rows.Count < 2 || Rounds(rows) is not { } rounds) return await WriteManyAsync(sender, table, rows, Bulk.Update, cancellationToken);

        var results = new PortaqorException?[rows.Count];
        foreach (var indexes in rounds)
        {
            var some = await WriteManyAsync(sender, table, [.. indexes.Select(i => rows[i])], Bulk.Update, cancellationToken);
            for (var i = 0; i < indexes.Count; i++) results[indexes[i]] = some[i];
        }

        return results;
    }

    /// <summary>A message silently ignores later updates to the same ID. Allocate separate rounds only on the first repetition.</summary>
    private static List<List<int>>? Rounds(IReadOnlyList<RowToWrite> rows)
    {
        var counts = new Dictionary<Guid, int>(rows.Count);
        List<List<int>>? rounds = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var id = rows[i].Id;
            var round = 0;
            if (!counts.TryAdd(id, 1))
            {
                rounds ??= [[.. Enumerable.Range(0, i)]];
                round = counts[id]++;
                if (round == rounds.Count) rounds.Add([]);
            }

            rounds?[round].Add(i);
        }

        return rounds;
    }

    private async Task<PortaqorException?[]> WriteManyAsync(
        DataverseSender sender, string table, IReadOnlyList<RowToWrite> rows, Bulk bulk, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];
        var info = await FindTableAsync(sender.Environment, table, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.Count <= RowsInMessage) return await WriteSomeAsync(sender, info, rows as RowToWrite[] ?? [.. rows], bulk, cancellationToken);

        var results = new PortaqorException?[rows.Count];
        PortaqorException? outage = null;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 1 + (rows.Count - 1) / RowsInMessage),
            new ParallelOptions { MaxDegreeOfParallelism = ParallelMessages, CancellationToken = cancellationToken },
            async (batch, token) =>
            {
                var start = batch * RowsInMessage;
                var count = Math.Min(RowsInMessage, rows.Count - start);
                // After an outage every further message would only wait for the same outage.
                if (Volatile.Read(ref outage) is { } known)
                {
                    Array.Fill(results, known, start, count);
                    return;
                }

                var chunk = new RowToWrite[count];
                for (var i = 0; i < count; i++) chunk[i] = rows[start + i];
                var errors = await WriteSomeAsync(sender, info, chunk, bulk, token);
                errors.CopyTo(results, start);
                if (errors.FirstOrDefault(error => error?.Code is ErrorCode.Unavailable) is { } unavailable) Volatile.Write(ref outage, unavailable);
            });
        return results;
    }

    /// <summary>One bulk message. Dataverse refuses all of its rows because of one, so they are then sent one by one.</summary>
    private async Task<PortaqorException?[]> WriteSomeAsync(DataverseSender sender, TableInfo table, RowToWrite[] rows, Bulk bulk, CancellationToken cancellationToken)
    {
        var isRepeated = false;
        // After a refused message for an elastic table nobody could say whose a row with a chosen ID is.
        var isOnlySingle = table.IsElastic && rows.Any(row => row.IsChosen);
        if (rows.Length > 1 && !isOnlySingle && !_withoutBulk.ContainsKey((sender.Environment, table.Name)))
        {
            var body = await bodies.WriteManyAsync(sender.Environment, table, rows, bulk is Bulk.Create, cancellationToken);
            var request = DataverseRequest.Post($"{table.EntitySet}/Microsoft.Dynamics.CRM.{bulk}Multiple{Tag(sender)}", table.Name, body) with { Effect = Describe(bulk) };
            try
            {
                using var answer = await client.SendAsync(sender, request, cancellationToken);
                return new PortaqorException?[rows.Length];
            }
            catch (PortaqorException exception) when (exception.InnerException is DataverseException cause)
            {
                if (cause.MayBeDone || exception.Code is ErrorCode.Unavailable) return await VerifyAsync(sender, table, rows, bulk, exception, cancellationToken);
                isRepeated = bulk is Bulk.Create && table.IsElastic;
                if (BulkUnsupported(cause, bulk)) _withoutBulk.TryAdd((sender.Environment, table.Name), true);
            }
        }

        var results = await WriteBatchAsync(sender, table, rows, bulk, cancellationToken);
        if (isRepeated) await CheckRepeatedCreatesAsync(sender, table, rows, results, cancellationToken);
        return results;
    }

    private static bool BulkUnsupported(DataverseException cause, Bulk bulk) =>
        cause.Status is HttpStatusCode.MethodNotAllowed || (bulk is Bulk.Create && cause.Status is HttpStatusCode.NotFound);

    private async Task CheckRepeatedCreatesAsync(DataverseSender sender, TableInfo table, RowToWrite[] rows, PortaqorException?[] results, CancellationToken cancellationToken)
    {
        // The good rows of the message are there, and the second request is refused for them. Portaqor made their IDs, so nobody else has them.
        var refused = Enumerable.Range(0, rows.Length).Where(i => results[i] is { Code: not ErrorCode.Unavailable }).ToList();
        if (refused.Count > 0 && await FindAsync(sender, table, [.. refused.Select(i => rows[i].Id)], cancellationToken) is { } found)
            foreach (var i in refused.Where(i => found.Contains(rows[i].Id))) results[i] = null;
    }

    private async Task<PortaqorException?[]> WriteBatchAsync(DataverseSender sender, TableInfo table, RowToWrite[] rows, Bulk bulk, CancellationToken cancellationToken)
    {
        var parts = new DataverseRequest[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var body = await bodies.WriteAsync(sender.Environment, table, rows[i].Values, bulk is Bulk.Create ? rows[i].Id : null, cancellationToken);
            parts[i] = bulk is Bulk.Create ? Creation(sender, table, body)
                : DataverseRequest.Patch($"{Address(table, rows[i].Id)}{Tag(sender)}", table.Name, body, DataverseRequest.AnyVersion) with { Effect = Describe(bulk) };
        }

        try
        {
            if (parts.Length == 1)
            {
                using var single = await client.SendAsync(sender, parts[0], cancellationToken);
                return [null];
            }

            using var answer = await client.SendAsync(sender, DataverseRequest.Batch(parts, continueOnError: true), cancellationToken);
            return [.. answer.Parts.Select((part, i) => part.Problem is { } problem ? problem.ToException(parts[i], !problem.NothingDone) : null)];
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException)
        {
            return await VerifyAsync(sender, table, rows, bulk, exception, cancellationToken);
        }
    }

    /// <summary>After an unknown outcome: new rows that exist were created. Everything else keeps the error.</summary>
    private async Task<PortaqorException?[]> VerifyAsync(DataverseSender sender, TableInfo table, RowToWrite[] rows, Bulk bulk, PortaqorException error, CancellationToken cancellationToken)
    {
        var found = bulk is Bulk.Create && IsUnknown(error) ? await FindAsync(sender, table, [.. rows.Select(row => row.Id)], cancellationToken) : null;
        return [.. rows.Select(row => found?.Contains(row.Id) == true ? null : error)];
    }

    /// <summary>Which of these rows exist. Null when nobody can say.</summary>
    private async Task<HashSet<Guid>?> FindAsync(DataverseSender sender, TableInfo table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadExistingAsync(sender, table, ids, cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException)
        {
            return null;
        }
    }

    private async Task<HashSet<Guid>> ReadExistingAsync(DataverseSender sender, TableInfo table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var plan = await compiler.CompileAsync(sender.Environment, table.Name, [], QueryUse.Internal, null, cancellationToken);
        var asApplication = sender with { ActsAs = null };
        return [.. (await reader.ReadAllAsync(asApplication, plan, RowPredicate.In(table.PrimaryKey, [.. ids.Cast<object>()]), cancellationToken)).Select(row => row.Id)];
    }

    /// <returns>Null when the first row does not exist, so that nothing can be said about its links.</returns>
    private async Task<bool?> IsLinkedAsync(DataverseSender sender, RowReference row, string relationship, RowReference other, CancellationToken cancellationToken)
    {
        var table = await FindTableAsync(sender.Environment, row.Table, cancellationToken);
        if ((await ReadExistingAsync(sender, table, [row.Id], cancellationToken)).Count == 0) return null;
        var target = await FindTableAsync(sender.Environment, other.Table, cancellationToken);
        var link = table.ManyToMany[relationship];
        var isFirst = (link.FirstTable, link.SecondTable) == (row.Table, other.Table);
        var through = isFirst ? new Intersect(link.Table, link.FirstColumn, link.SecondColumn) : new Intersect(link.Table, link.SecondColumn, link.FirstColumn);
        var plan = await compiler.CompileAsync(sender.Environment, table.Name, [], QueryUse.Internal, null, cancellationToken);
        var linked = RowPredicate.AllOf(
            RowPredicate.Equal(table.PrimaryKey, row.Id),
            RowPredicate.Related(target.Name, target.PrimaryKey, table.PrimaryKey, RowPredicate.Equal(target.PrimaryKey, other.Id), through));
        return (await reader.ReadAllAsync(sender with { ActsAs = null }, plan, linked, cancellationToken)).Count > 0;
    }

    private async Task<(string Link, string Target)> FindLinkAsync(EnvironmentRuntime environment, RowReference row, string relationship, RowReference other, CancellationToken cancellationToken)
    {
        var (table, target) = (await FindTableAsync(environment, row.Table, cancellationToken), await FindTableAsync(environment, other.Table, cancellationToken));
        if (!table.ManyToMany.TryGetValue(relationship, out var link)) throw new InvalidOperationException($"'{relationship}' is no many-to-many relationship of '{row.Table}'.");
        var name = (link.FirstTable, link.SecondTable) == (row.Table, other.Table) ? link.FirstNavigation
            : (link.SecondTable, link.FirstTable) == (row.Table, other.Table) ? link.SecondNavigation
            : throw new InvalidOperationException($"'{relationship}' does not connect '{row.Table}' with '{other.Table}'.");
        return ($"{Address(table, row.Id)}/{name}", Address(target, other.Id));
    }

    private static DataverseRequest Creation(DataverseSender sender, TableInfo table, ReadOnlyMemory<byte> body) =>
        DataverseRequest.Post($"{table.EntitySet}{Tag(sender)}", table.Name, body) with { Effect = Describe(Bulk.Create) };

    private static string Describe(Bulk bulk) => bulk is Bulk.Create ? "creation of rows" : "update of rows";

    private static string Address(TableInfo table, Guid id) => $"{table.EntitySet}({id:D})";

    /// <summary>A plug-in finds the reference of the call in the shared variable <c>tag</c>. It never names a person.</summary>
    public static string Tag(DataverseSender sender) => $"?tag={Uri.EscapeDataString(sender.Call?.Reference ?? "")}";

    private static bool IsUnknown(PortaqorException exception) => exception.InnerException is DataverseException { MayBeDone: true };
}
