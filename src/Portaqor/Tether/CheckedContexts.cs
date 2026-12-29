using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>Reports every write that happened, or may have happened, to Threshold.</summary>
internal static class WriteReport
{
    /// <param name="access">Where to report.</param>
    /// <param name="call">The call that writes.</param>
    /// <param name="table">The table.</param>
    /// <param name="id">The row, or null for several.</param>
    /// <param name="names">The written columns or the relationship. Null: created or deleted.</param>
    /// <param name="write">The write.</param>
    public static async Task ReportingAsync(this IAccessControl access, CallState call, string table, Guid? id, IReadOnlyCollection<string>? names, Func<Task> write)
    {
        try
        {
            await write();
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { MayBeDone: false })
        {
            // Refused, so nothing has changed.
            throw;
        }
        catch
        {
            access.AccessChanged(call.Site.Environment, table, id, names);
            throw;
        }

        access.AccessChanged(call.Site.Environment, table, id, names);
    }

    /// <summary>The result of a bulk write. An outage is no failure of single rows, so it throws.</summary>
    public static BulkResult ToResult(IReadOnlyList<Guid> ids, IReadOnlyList<PortaqorException?> errors)
    {
        if (errors.FirstOrDefault(error => error?.Code is ErrorCode.Unavailable) is { } outage) throw outage;
        return new BulkResult(
            [.. ids.Select((id, i) => errors[i] is null ? id : (Guid?)null)],
            [.. errors.Index().Where(item => item.Item is not null).Select(item => new ItemFailure(item.Index, ErrorCodes.Text(item.Item!.Code)))]);
    }

    public static DataRules RulesOf(CallState call) => call.Definition?.Data ?? throw new InvalidOperationException($"{call.Name} has no declared table.");
}

/// <summary>Traverse can hold the gate or replace the filter during a read. Retry once before calling consumer constructors.</summary>
internal static class CheckedRead
{
    public static async Task<(T Value, RowAccess Access)> ReadAsync<T>(CallState call, Func<RowAccess, Task<T>> read, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await call.Gate.PassAsync(cancellationToken);
            var allowed = call.Decision?.Access ?? throw new PortaqorException(ErrorCode.Denied, $"{call.Name} has no decision about rows.");
            var value = await read(allowed);
            await call.Gate.PassAsync(cancellationToken);
            if (StillAllowed(call, allowed)) return (value, allowed);
        }

        throw AccessChanged();
    }

    public static bool StillAllowed(CallState call, RowAccess previous)
    {
        var current = call.Decision?.Access;
        if (ReferenceEquals(previous, current)) return true;
        return (previous, current) switch
        {
            (RowAccess.Application a, RowAccess.Application b) => a.Where.Key == b.Where.Key,
            (RowAccess.Mapped a, RowAccess.Mapped b) => a.User == b.User && a.Where.Key == b.Where.Key && a.Beside.Key == b.Beside.Key,
            (RowAccess.Refused, RowAccess.Refused) => true,
            _ => false,
        };
    }

    public static PortaqorException AccessChanged() => new(ErrorCode.Unavailable, "Access changed while reading rows.");
}

/// <summary>The one row of a call. Its version, and nothing else, moves with every write.</summary>
internal sealed class CheckedRecord : IRecord
{
    private readonly IDataverseConnection _connection;
    private readonly IAccessControl _access;
    private readonly ITableCatalog _catalog;
    private readonly CallState _call;
    private readonly DataRules _rules;

    /// <summary>1: the values in the call were read just now and nobody has seen them.</summary>
    private int _isFresh = 1;

    /// <summary>The version in the call is an old one, because Dataverse did not send the new one.</summary>
    private volatile bool _isStale;

    public CheckedRecord(IDataverseConnection connection, IAccessControl access, ITableCatalog catalog, CallState call, CheckedRow row)
    {
        (_connection, _access, _catalog, _call) = (connection, access, catalog, call);
        _rules = WriteReport.RulesOf(call);
        (Id, Table) = (row.Id, row.Table);
        call.Row = row;
    }

    public Guid Id { get; }

    public string Table { get; }

    public string Version => _isStale ? throw new InvalidOperationException("The new version of the row is not known. Call ReadAsync first.") : _call.Row!.ETag;

    /// <remarks>The first call uses what was read with the check, while its access is still current. Every later one asks Dataverse.</remarks>
    public async Task<T> ReadAsync<T>(CancellationToken cancellationToken) where T : class
    {
        var key = (await _catalog.FindAsync(_call.Site.Environment, Table, cancellationToken))?.PrimaryKey ?? "";
        foreach (var column in RowMapper<T>.Columns)
        {
            if (column.Alias is not null || (column.Column is { } name && name != key && !IsDeclared(name)))
                throw new InvalidOperationException($"{_rules.Label} does not declare the column '{column.Name}', which {typeof(T).Name} reads. Add it to Reads.");
        }

        await _call.Gate.PassAsync(cancellationToken);
        var row = _call.Row!;
        if (Interlocked.Exchange(ref _isFresh, 0) == 0 || _isStale || !CheckedRead.StillAllowed(_call, row.Access)) row = await ReadAgainAsync(cancellationToken);
        // What only the check needed is not for the handler.
        var values = row.Values.Values.Where(value => value.Key == Row.VersionColumn || IsDeclared(value.Key.Split('@')[0])).ToDictionary(StringComparer.Ordinal);
        if (RowMapper<T>.Columns.Any(column => column.Column == key)) values[key] = Id;
        var result = RowMapper<T>.Read(new Row(row.Table, row.Id, values));
        await _call.Gate.PassAsync(cancellationToken);
        if (!CheckedRead.StillAllowed(_call, row.Access)) throw CheckedRead.AccessChanged();
        return result;
    }

    public async Task UpdateAsync(object values, CancellationToken cancellationToken)
    {
        Require(Privilege.Write);
        var current = await CurrentAsync(cancellationToken);
        var update = await _access.CheckUpdateAsync(_call, _rules, current, RowValues.From(values), cancellationToken);
        CheckVersion(current, update.Row);
        // Only lookups that have these values already.
        if (update.Values.Count == 0) return;
        CheckedRow? changed = null;
        // Until the answer is here, nobody knows which version is the last.
        _isStale = true;
        try
        {
            await _access.ReportingAsync(_call, Table, Id, [.. update.Values.Keys], async () => changed = await _connection.UpdateAsync(_call, update, cancellationToken));
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { MayBeDone: false })
        {
            // The old version is still the one that the handler knows, so after a conflict another attempt does not succeed by itself. Only a new
            // read brings the new version.
            _isStale = false;
            Volatile.Write(ref _isFresh, 0);
            throw;
        }

        if (changed is not null)
        {
            _call.Row = changed;
            _isStale = false;
            Volatile.Write(ref _isFresh, 1);
            return;
        }

        // The answer had no row. The version is read now. The update itself is done.
        try
        {
            await ReadAgainAsync(cancellationToken);
            Volatile.Write(ref _isFresh, 1);
        }
        catch (PortaqorException)
        {
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken)
    {
        Require(Privilege.Delete);
        var current = await CurrentAsync(cancellationToken);
        var row = await _access.CheckDeleteAsync(_call, _rules, current, cancellationToken);
        CheckVersion(current, row);
        // If Dataverse refuses a stale version, the next explicit read must fetch the row again.
        Volatile.Write(ref _isFresh, 0);
        await _access.ReportingAsync(_call, Table, Id, null, () => _connection.DeleteAsync(_call, row, cancellationToken));
        _call.MarkDeleted(Table, Id);
        _isStale = true;
    }

    public Task LinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => LinkAsync(relationship, id, _connection.LinkAsync, cancellationToken);

    public Task UnlinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => LinkAsync(relationship, id, _connection.UnlinkAsync, cancellationToken);

    private async Task LinkAsync(string relationship, Guid id, Func<CallState, CheckedLink, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        if (!_rules.Links.Any(link => link.Name == relationship)) throw new InvalidOperationException($"{_rules.Label} does not declare the relationship '{relationship}'. Add Links.");
        var current = await CurrentAsync(cancellationToken);
        var checkedLink = await _access.CheckLinkAsync(_call, _rules, current, relationship, id, cancellationToken);
        CheckVersion(current, checkedLink.Row);
        await _access.ReportingAsync(_call, Table, Id, [relationship], () => write(_call, checkedLink, cancellationToken));
    }

    // A permission check can read a newer row. Only an explicit read by the handler can accept that version.
    private void CheckVersion(CheckedRow current, CheckedRow checkedRow)
    {
        if (current.ETag == checkedRow.ETag) return;
        Volatile.Write(ref _isFresh, 0);
        throw new PortaqorException(ErrorCode.Conflict, "The row changed while the call was running.");
    }

    /// <summary>A handler cannot do more than the registration says.</summary>
    private void Require(Privilege privilege)
    {
        if (!_rules.Named.HasFlag(privilege)) throw new InvalidOperationException($"{_rules.Label} is registered without {privilege}.");
    }

    private bool IsDeclared(string column) => _rules.Reads.Contains(column) || _rules.Lookups.Any(lookup => lookup.Name == column);

    private async ValueTask<CheckedRow> CurrentAsync(CancellationToken cancellationToken) => _isStale ? await ReadAgainAsync(cancellationToken) : _call.Row!;

    private async Task<CheckedRow> ReadAgainAsync(CancellationToken cancellationToken)
    {
        var old = _call.Row!;
        var columns = old.Values.Values.Keys.Where(name => !name.Contains('@', StringComparison.Ordinal)).ToList();
        var (row, _) = await CheckedRead.ReadAsync(_call, allowed => _connection.FindAsync(_call, allowed, Table, Id, columns, cancellationToken), cancellationToken);
        if (row is null) throw new PortaqorException(ErrorCode.Denied, $"The row of '{Table}' does not exist any more, or it is not allowed any more.");
        _call.Row = row;
        _isStale = false;
        return row;
    }
}

/// <summary>The rows of a list. The access is taken from the call for every page.</summary>
internal sealed class CheckedList(IDataverseConnection connection, IAccessControl access, TimeProvider time, CallState call) : IRecordList
{
    /// <summary>The oldest decision for another page of a long list.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    public async Task<Page<T>> QueryAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class =>
        (await ReadPageAsync<T>(query, page, cancellationToken)).Page;

    private async Task<(Page<T> Page, RowAccess Access)> ReadPageAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        var (rows, allowed) = await CheckedRead.ReadAsync(call,
            scope => connection.QueryAsync(call, scope, WriteReport.RulesOf(call), query.ForResult<T>(), page, cancellationToken), cancellationToken);
        var result = new Page<T>([.. rows.Items.Select(RowMapper<T>.Read)], rows.NextToken);
        await call.Gate.PassAsync(cancellationToken);
        if (!CheckedRead.StillAllowed(call, allowed)) throw CheckedRead.AccessChanged();
        return (result, allowed);
    }

    public async IAsyncEnumerable<T> QueryAllAsync<T>(FetchQuery query, [EnumeratorCancellation] CancellationToken cancellationToken) where T : class
    {
        string? token = null;
        do
        {
            // The access of a job is renewed by Traverse while it runs.
            if (call is { Kind: CallKind.Operation, Input: { } input, Definition: { } definition } && time.GetElapsedTime(call.DecidedAt) > MaxAge)
            {
                var request = AccessRequest.For(call, definition, input);
                if (request.MaxAge > MaxAge) request = request with { MaxAge = MaxAge };
                call.Renew(await access.DecideAsync(request, cancellationToken));
            }

            var (page, allowed) = await ReadPageAsync<T>(query, new PageRequest(token, 500), cancellationToken);
            foreach (var row in page.Items)
            {
                // Once a row has been handed out, replaying the page could duplicate or skip rows.
                await call.Gate.PassAsync(cancellationToken);
                if (!CheckedRead.StillAllowed(call, allowed)) throw CheckedRead.AccessChanged();
                yield return row;
            }

            token = page.NextToken;
        }
        while (token is not null);
    }
}

/// <summary>New rows of the declared table.</summary>
internal sealed partial class CheckedNewRows(IDataverseConnection connection, IAccessControl access, ChosenRows chosen, CallState call) : INewRecords
{
    private const int MostReasons = 10;

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Refused} of {Count} new rows of {Table} were refused ({Code}): {Reason}")]
    private static partial void LogRefusedRows(ILogger logger, int refused, int count, string table, string code, string reason);

    public async Task<Guid> CreateAsync(object values, CancellationToken cancellationToken)
    {
        var answers = await CheckAsync([values], cancellationToken);
        var create = answers[0].Create ?? throw answers[0].Refusal!;
        await access.ReportingAsync(call, create.Table, create.Id, null, () => connection.CreateAsync(call, create, cancellationToken));
        return create.Id;
    }

    public async Task<Guid> CreateAsync(Guid id, object values, CancellationToken cancellationToken)
    {
        var answers = await CheckAsync([values], cancellationToken);
        var create = (answers[0].Create ?? throw answers[0].Refusal!) with { Id = id, IsChosen = true };
        PortaqorException? error = null;
        await access.ReportingAsync(call, create.Table, id, null, async () => error = (await CreateChosenAsync([create], cancellationToken))[0]);
        return error is null ? id : throw error;
    }

    public Task<BulkResult> CreateManyAsync(IReadOnlyList<object> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return CreateManyAsync(rows, null, cancellationToken);
    }

    public Task<BulkResult> CreateManyAsync(IReadOnlyList<RowCreate> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return CreateManyAsync([.. rows.Select(row => row.Values)], [.. rows.Select(row => row.Id)], cancellationToken);
    }

    /// <summary><c>ids</c>: The chosen ones, or null.</summary>
    private async Task<BulkResult> CreateManyAsync(IReadOnlyList<object> rows, IReadOnlyList<Guid>? ids, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return new BulkResult([], []);
        var answers = await CheckAsync(rows, cancellationToken);
        if (ids is not null) answers = [.. answers.Select((answer, i) => answer.Create is { } create ? answer with { Create = create with { Id = ids[i], IsChosen = true } } : answer)];
        var errors = answers.Select(answer => answer.Refusal).ToArray();
        var allowed = Enumerable.Range(0, answers.Count).Where(i => answers[i].Create is not null).ToList();
        if (allowed.Count > 0)
        {
            await access.ReportingAsync(call, WriteReport.RulesOf(call).Table!, null, null, async () =>
            {
                CheckedCreate[] creates = [.. allowed.Select(i => answers[i].Create!)];
                var results = await (ids is null ? connection.CreateManyAsync(call, creates, cancellationToken) : CreateChosenAsync(creates, cancellationToken));
                for (var i = 0; i < allowed.Count; i++) errors[allowed[i]] = results[i];
            });
        }

        LogRefused(rows.Count, errors);
        return WriteReport.ToResult([.. answers.Select(answer => answer.Create?.Id ?? Guid.Empty)], errors);
    }

    private async Task<IReadOnlyList<PortaqorException?>> CreateChosenAsync(CheckedCreate[] creates, CancellationToken cancellationToken) => await chosen.CreateAsync(
        call, creates[0].Table, [.. creates.Select(create => create.Id)], some => connection.CreateManyAsync(call, [.. some.Select(i => creates[i])], cancellationToken), cancellationToken);

    /// <summary>The result has a code only for a row, so why rows were refused is logged: each reason once.</summary>
    private void LogRefused(int count, IReadOnlyList<PortaqorException?> errors)
    {
        // An outage is thrown, so its reason is not lost. A consumer's rows can give many reasons, and a few tell enough.
        foreach (var reason in errors.OfType<PortaqorException>().Where(error => error.Code is not ErrorCode.Unavailable).GroupBy(error => (error.Code, error.Message)).Take(MostReasons))
            LogRefusedRows(call.Logger, reason.Count(), count, WriteReport.RulesOf(call).Table!, ErrorCodes.Text(reason.Key.Code), reason.Key.Message);
    }

    private async Task<IReadOnlyList<CreateAnswer>> CheckAsync(IReadOnlyList<object> rows, CancellationToken cancellationToken)
    {
        var rules = WriteReport.RulesOf(call);
        if (!rules.Named.HasFlag(Privilege.Create)) throw new InvalidOperationException($"{rules.Label} is registered without {Privilege.Create}.");
        await call.Gate.PassAsync(cancellationToken);
        return await access.CheckCreatesAsync(call, rules, [.. rows.Select(RowValues.From)], cancellationToken);
    }
}
