using Portaqor.Threshold;

namespace Portaqor.Calls;

/// <summary>A shared grant proves access to an ID. It cannot supply fresh column values or a version.</summary>
internal sealed class SharedCheckRecord(CheckedRow row) : IRecord
{
    public Guid Id => row.Id;
    public string Table => row.Table;
    public string Version => throw NoData();

    public Task<T> ReadAsync<T>(CancellationToken cancellationToken) where T : class => throw NoData();

    public Task UpdateAsync(object values, CancellationToken cancellationToken) => throw Refused();
    public Task DeleteAsync(CancellationToken cancellationToken) => throw Refused();
    public Task LinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => throw Refused();
    public Task UnlinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => throw Refused();

    internal static InvalidOperationException Refused() =>
        new("SharesRecordCheck forbids Dataverse writes, messages and token access. Remove SharesRecordCheck to perform this action.");

    private static InvalidOperationException NoData() =>
        new("SharesRecordCheck exposes only the record ID and table. Remove SharesRecordCheck to read columns or the current version.");
}

/// <summary>Also guards the application interface of a double, before even asking for its implementation.</summary>
internal sealed class SharedCheckApplication(Func<IDataverse> create) : IDataverse
{
    private readonly Lazy<IDataverse> _reader = new(create);

    public Uri Url => _reader.Value.Url;

    public Task<T?> ReadAsync<T>(string table, Guid id, CancellationToken cancellationToken) where T : class =>
        _reader.Value.ReadAsync<T>(table, id, cancellationToken);

    public Task<Row?> ReadAsync(string table, Guid id, IReadOnlyList<string> columns, CancellationToken cancellationToken) =>
        _reader.Value.ReadAsync(table, id, columns, cancellationToken);

    public Task<Page<T>> QueryAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class =>
        _reader.Value.QueryAsync<T>(query, page, cancellationToken);

    public IAsyncEnumerable<T> QueryAllAsync<T>(FetchQuery query, CancellationToken cancellationToken) where T : class =>
        _reader.Value.QueryAllAsync<T>(query, cancellationToken);

    public Task<string> GetTokenAsync(CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<Guid> CreateAsync(string table, object values, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<Guid> CreateAsync(string table, Guid id, object values, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task UpdateAsync(string table, Guid id, object values, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<Guid> UpsertAsync(string table, IReadOnlyList<string> key, object values, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task DeleteAsync(string table, Guid id, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task LinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task UnlinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<TResult> ExecuteAsync<TResult>(string message, object? parameters, CancellationToken cancellationToken) where TResult : class => throw SharedCheckRecord.Refused();
    public Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<object> rows, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<RowCreate> rows, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<BulkResult> UpdateManyAsync(string table, IReadOnlyList<RowUpdate> rows, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
    public Task<BulkResult> UpsertManyAsync(string table, IReadOnlyList<string> key, IReadOnlyList<object> rows, CancellationToken cancellationToken) => throw SharedCheckRecord.Refused();
}
