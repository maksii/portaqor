using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>What <see cref="ApplicationDataverse"/> uses. Singleton.</summary>
internal sealed record DataverseTools(
    DataverseClient Client, DataverseTokens Tokens, DataverseReader Reader, DataverseWriter Writer, QueryCompiler Compiler, PageTokens Pages, IAccessControl Access, Registrations Registrations,
    ChosenRows Chosen);

/// <summary>
/// Dataverse with all rights of the application user. No permission is checked here. The columns for signing in to the portal stay closed, every
/// write needs an existing row or makes a new one, and the originator is stamped.
/// </summary>
internal sealed partial class ApplicationDataverse(DataverseTools tools, CallState call) : IDataverse
{
    /// <summary>Two callers with one key can meet, and a row can be deleted in between. More often than this it is no coincidence.</summary>
    private const int UpsertAttempts = 3;

    /// <summary>Message names and members are written as Dataverse names them.</summary>
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private DataverseSender Sender => DataverseSender.For(call);

    public Uri Url => call.Site.Environment.Url;

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        // From here on nobody can say what the handler changes.
        call.BeginDataverseEffect("use of a Dataverse token");
        await call.Gate.PassAsync(cancellationToken);
        return await tools.Tokens.GetAsync(call.Site.Environment, Sender.Purpose, cancellationToken);
    }

    public async Task<T?> ReadAsync<T>(string table, Guid id, CancellationToken cancellationToken) where T : class
    {
        var columns = RowMapper<T>.Columns;
        if (columns.Count == 0) throw new InvalidOperationException("Name the columns to read a Row.");
        if (columns.FirstOrDefault(column => column.Alias is not null) is { } joined) throw new InvalidOperationException($"'{joined.Name}' belongs to a joined table. Use a query.");
        return await ReadAsync(table, id, [.. columns.Select(column => column.Column).OfType<string>().Distinct()], cancellationToken) is { } row ? RowMapper<T>.Read(row) : null;
    }

    public async Task<Row?> ReadAsync(string table, Guid id, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var plan = await tools.Compiler.CompileAsync(call.Site.Environment, table, columns, QueryUse.Application, null, cancellationToken);
        var result = await tools.Reader.ReadAsync(Sender, plan, RowPredicate.Equal(plan.Table.PrimaryKey, id), new QueryPage(1), cancellationToken);
        return result.Rows.SingleOrDefault();
    }

    public async Task<Page<T>> QueryAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        if (page.Size is < 1 or > DataverseConnection.LargestPage) throw new PortaqorException(ErrorCode.Invalid, $"A page has 1 to {DataverseConnection.LargestPage} rows, not {page.Size}.");
        // A token of a filtered list does not work here, and the other way round.
        var scope = PageTokens.ScopeOf(call, "unrestricted", query.Root, page.Size, page.Token);
        var wanted = page.Token is { } token ? tools.Pages.Read(scope, token, page.Size) : new QueryPage(page.Size);
        var result = await ReadPageAsync(query.ForResult<T>(), wanted, cancellationToken);
        return new Page<T>([.. result.Rows.Select(RowMapper<T>.Read)], result.Next is { } next ? tools.Pages.Write(scope, next) : null);
    }

    public async IAsyncEnumerable<T> QueryAllAsync<T>(FetchQuery query, [EnumeratorCancellation] CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        query = query.ForResult<T>();
        for (QueryPage? next = new QueryPage(DataverseConnection.LargestPage); next is { } page;)
        {
            var result = await ReadPageAsync(query, page, cancellationToken);
            foreach (var row in result.Rows) yield return RowMapper<T>.Read(row);
            next = result.Next;
        }
    }

    public async Task<Guid> CreateAsync(string table, object values, CancellationToken cancellationToken)
    {
        var row = new RowToWrite(Guid.CreateVersion7(), await StampAsync(table, RowValues.From(values), true, cancellationToken));
        await CreateAsync(table, row, cancellationToken);
        return row.Id;
    }

    public async Task<Guid> CreateAsync(string table, Guid id, object values, CancellationToken cancellationToken)
    {
        RowToWrite[] row = [new(id, await StampAsync(table, RowValues.From(values), true, cancellationToken), true)];
        return (await CreateChosenAsync(table, id, row, cancellationToken))[0] is { } error ? throw error : id;
    }

    public async Task UpdateAsync(string table, Guid id, object values, CancellationToken cancellationToken) =>
        await UpdateAsync(table, new RowToWrite(id, await StampAsync(table, RowValues.From(values), false, cancellationToken)), cancellationToken);

    public async Task<Guid> UpsertAsync(string table, IReadOnlyList<string> key, object values, CancellationToken cancellationToken) =>
        await UpsertAsync(await KeyAsync(table, key, cancellationToken), key, RowValues.From(values), cancellationToken);

    public async Task DeleteAsync(string table, Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await tools.Access.ReportingAsync(call, table, id, null, () => tools.Writer.DeleteAsync(Sender, table, id, DataverseRequest.AnyVersion, cancellationToken));
        }
        catch (PortaqorException exception) when (IsMissing(exception))
        {
        }

        call.MarkDeleted(table, id);
    }

    public Task LinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken) =>
        tools.Access.ReportingAsync(call, row.Table, row.Id, [relationship], () => tools.Writer.LinkAsync(Sender, row, relationship, other, cancellationToken));

    public Task UnlinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken) =>
        tools.Access.ReportingAsync(call, row.Table, row.Id, [relationship], () => tools.Writer.UnlinkAsync(Sender, row, relationship, other, cancellationToken));

    public async Task<TResult> ExecuteAsync<TResult>(string message, object? parameters, CancellationToken cancellationToken) where TResult : class
    {
        // It becomes the address, so nothing but a name fits.
        if (message is null || !MessageName().IsMatch(message)) throw new ArgumentException("A message is a name such as smp_CloseOrder.", nameof(message));
        var body = JsonSerializer.SerializeToUtf8Bytes(parameters ?? new object(), parameters?.GetType() ?? typeof(object), Json);
        using var answer = await tools.Client.SendAsync(Sender, DataverseRequest.Post($"{message}{DataverseWriter.Tag(Sender)}", message, body) with { Effect = "call of a Dataverse message" }, cancellationToken);
        if (typeof(TResult) == typeof(None)) return (TResult)(object)None.Value;
        return answer.Json is { } json && json.Deserialize<TResult>(Json) is { } result ? result : throw new PortaqorException(ErrorCode.Failed, $"{message} returned nothing that could be read as {typeof(TResult).Name}.");
    }

    public async Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<object> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var creates = new RowToWrite[rows.Count];
        for (var i = 0; i < creates.Length; i++) creates[i] = new RowToWrite(Guid.CreateVersion7(), await StampAsync(table, RowValues.From(rows[i]), true, cancellationToken));
        return WriteReport.ToResult([.. creates.Select(row => row.Id)], await CreateManyAsync(table, creates, cancellationToken));
    }

    public async Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<RowCreate> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var creates = new RowToWrite[rows.Count];
        for (var i = 0; i < creates.Length; i++) creates[i] = new RowToWrite(rows[i].Id, await StampAsync(table, RowValues.From(rows[i].Values), true, cancellationToken), true);
        return WriteReport.ToResult([.. creates.Select(row => row.Id)], await CreateChosenAsync(table, null, creates, cancellationToken));
    }

    public async Task<BulkResult> UpdateManyAsync(string table, IReadOnlyList<RowUpdate> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var updates = new RowToWrite[rows.Count];
        for (var i = 0; i < updates.Length; i++) updates[i] = new RowToWrite(rows[i].Id, await StampAsync(table, RowValues.From(rows[i].Values), false, cancellationToken));
        return WriteReport.ToResult([.. updates.Select(row => row.Id)], await UpdateManyAsync(table, updates, cancellationToken));
    }

    public async Task<BulkResult> UpsertManyAsync(string table, IReadOnlyList<string> key, IReadOnlyList<object> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var info = await KeyAsync(table, key, cancellationToken);
        var values = rows.Select(RowValues.From).ToList();
        var found = await tools.Reader.FindManyAsync(Sender, [.. values.Select(row => (info, Where(info, key, row)))], cancellationToken);
        // One bulk message has no order, so a key that comes again waits until its first row is written.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isRepeated = values.Select(row => !known.Add(string.Join('\n', key.Select(column => FetchForm.Text(row[column]))))).ToList();
        var writes = new RowToWrite[values.Count];
        for (var i = 0; i < writes.Length; i++) writes[i] = new RowToWrite(found[i] ?? Guid.CreateVersion7(), await StampAsync(table, values[i], found[i] is null, cancellationToken));
        var errors = new PortaqorException?[writes.Length];
        foreach (var isNew in (bool[])[false, true])
        {
            var some = Enumerable.Range(0, writes.Length).Where(i => !isRepeated[i] && found[i] is null == isNew).ToList();
            RowToWrite[] batch = [.. some.Select(i => writes[i])];
            var results = isNew ? await CreateManyAsync(table, batch, cancellationToken) : await UpdateManyAsync(table, batch, cancellationToken);
            for (var i = 0; i < some.Count; i++) errors[some[i]] = results[i];
        }

        var ids = writes.Select(row => row.Id).ToArray();
        for (var i = 0; i < errors.Length; i++)
        {
            // A second caller with the same key can have created or deleted the row meanwhile.
            if (!isRepeated[i] && !(errors[i] is { } error && (error.Code is ErrorCode.Conflict || IsMissing(error)))) continue;
            try
            {
                ids[i] = await UpsertAsync(info, key, values[i], cancellationToken);
                errors[i] = null;
            }
            catch (PortaqorException exception)
            {
                errors[i] = exception;
            }
        }

        return WriteReport.ToResult(ids, errors);
    }

    private async Task<Guid> UpsertAsync(TableInfo table, IReadOnlyList<string> key, Dictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var where = Where(table, key, values);
        for (var attempt = 1; ; attempt++)
        {
            var found = (await tools.Reader.FindManyAsync(Sender, [(table, where)], cancellationToken))[0];
            var row = new RowToWrite(found ?? Guid.CreateVersion7(), await StampAsync(table.Name, values, found is null, cancellationToken));
            try
            {
                await (found is null ? CreateAsync(table.Name, row, cancellationToken) : UpdateAsync(table.Name, row, cancellationToken));
                return row.Id;
            }
            catch (PortaqorException exception) when (attempt < UpsertAttempts && (found is null ? exception.Code is ErrorCode.Conflict : IsMissing(exception)))
            {
            }
        }
    }

    private Task CreateAsync(string table, RowToWrite row, CancellationToken cancellationToken) =>
        tools.Access.ReportingAsync(call, table, row.Id, null, () => tools.Writer.CreateAsync(Sender, table, row, cancellationToken));

    private Task UpdateAsync(string table, RowToWrite row, CancellationToken cancellationToken) =>
        tools.Access.ReportingAsync(call, table, row.Id, [.. row.Values.Keys], () => tools.Writer.UpdateAsync(Sender, table, row, DataverseRequest.AnyVersion, null, cancellationToken));

    private async Task<PortaqorException?[]> CreateManyAsync(string table, RowToWrite[] rows, CancellationToken cancellationToken)
    {
        PortaqorException?[] errors = [];
        if (rows.Length > 0) await tools.Access.ReportingAsync(call, table, null, null, async () => errors = await tools.Writer.CreateManyAsync(Sender, table, rows, cancellationToken));
        return errors;
    }

    private async Task<PortaqorException?[]> CreateChosenAsync(string table, Guid? id, RowToWrite[] rows, CancellationToken cancellationToken)
    {
        PortaqorException?[] errors = [];
        if (rows.Length == 0) return errors;
        // Reported also for a row that was there: the attempt that created it may not have come so far.
        await tools.Access.ReportingAsync(call, table, id, null, async () => errors = await tools.Chosen.CreateAsync(
            call, table, [.. rows.Select(row => row.Id)], async some => await tools.Writer.CreateManyAsync(Sender, table, [.. some.Select(i => rows[i])], cancellationToken), cancellationToken));
        return errors;
    }

    private async Task<PortaqorException?[]> UpdateManyAsync(string table, RowToWrite[] rows, CancellationToken cancellationToken)
    {
        PortaqorException?[] errors = [];
        string[] names = [.. rows.SelectMany(row => row.Values.Keys).Distinct()];
        if (rows.Length > 0) await tools.Access.ReportingAsync(call, table, null, names, async () => errors = await tools.Writer.UpdateManyAsync(Sender, table, rows, cancellationToken));
        return errors;
    }

    private async Task<QueryResult> ReadPageAsync(FetchQuery query, QueryPage page, CancellationToken cancellationToken)
    {
        var plan = await tools.Compiler.CompileAsync(call.Site.Environment, query.Root, QueryUse.Application, null, cancellationToken);
        return query.MatchesNothing ? new QueryResult([], null) : await tools.Reader.ReadAsync(Sender, plan, RowPredicate.Everything, page, cancellationToken);
    }

    private async ValueTask<Dictionary<string, object?>> StampAsync(string table, Dictionary<string, object?> values, bool creating, CancellationToken cancellationToken)
    {
        if (!tools.Registrations.Stamps.TryGetValue(table, out var stamp)) return values;
        var stamped = new Dictionary<string, object?>(values, StringComparer.Ordinal);
        // On a row that exists the column of its creation keeps what it holds, whatever a handler passes on.
        if (!creating && stamp.OnCreate is { } created && created != stamp.OnUpdate) stamped.Remove(created);
        foreach (var (column, value) in OriginatorStamp.For(stamp, await tools.Writer.FindTableAsync(call.Site.Environment, table, cancellationToken), call, creating)) stamped[column] = value;
        return stamped;
    }

    /// <summary>Without a key in Dataverse two callers at the same time would create two rows.</summary>
    private async Task<TableInfo> KeyAsync(string table, IReadOnlyList<string> key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var info = await tools.Writer.FindTableAsync(call.Site.Environment, table, cancellationToken);
        return info.Keys.Any(known => known.SetEquals(key)) ? info : throw new InvalidOperationException($"'{table}' has no alternate key with the columns {string.Join(", ", key)}.");
    }

    private static RowPredicate Where(TableInfo table, IReadOnlyList<string> key, Dictionary<string, object?> values) =>
        RowPredicate.AllOf(key.Select(column => values.GetValueOrDefault(column) switch
        {
            null => throw new InvalidOperationException($"The key column '{column}' of '{table.Name}' needs a value."),
            RowReference reference => RowPredicate.Equal(column, reference.Id),
            int[] => throw new InvalidOperationException($"The column '{column}' of '{table.Name}' cannot be a key."),
            var value => RowPredicate.Equal(column, value),
        }));

    private static bool IsMissing(PortaqorException exception) => exception.InnerException is DataverseException { Status: HttpStatusCode.NotFound };

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MessageName();
}
