namespace Portaqor.Testing;

/// <summary>
/// A row in memory for a handler that has a record. It checks neither rules nor declared columns: use <see cref="PortaqorTestHost"/> for those.
/// </summary>
public sealed class RecordDouble : IRecord
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, object?> _values;
    private readonly List<string> _links = [];
    private int _version = 1;

    /// <summary>With the values of its columns, as in <see cref="Row.Create"/>.</summary>
    public RecordDouble(string table, Guid id, IReadOnlyDictionary<string, object?> values)
    {
        // Checks the names and the types of the values.
        _values = new Dictionary<string, object?>(Row.Create(table, id, values).Values, StringComparer.Ordinal);
        (Table, Id) = (table, id);
    }

    /// <inheritdoc/>
    public Guid Id { get; }

    /// <inheritdoc/>
    public string Table { get; }

    /// <summary>Changes with every update.</summary>
    public string Version => $"W/\"{Volatile.Read(ref _version)}\"";

    /// <summary>True after <see cref="DeleteAsync"/>.</summary>
    public bool IsDeleted { get; private set; }

    /// <summary>The links that exist now, each as the relationship, a slash and the ID of the other row.</summary>
    public IReadOnlyList<string> Links
    {
        get
        {
            lock (_lock) return [.. _links];
        }
    }

    /// <summary>The value of a column now. Null when it has none.</summary>
    public object? this[string column]
    {
        get
        {
            lock (_lock) return _values.GetValueOrDefault(column);
        }
    }

    /// <inheritdoc/>
    public Task<T> ReadAsync<T>(CancellationToken cancellationToken) where T : class => DoAsync(
        () => RowMapper<T>.Read(new Row(Table, Id, new Dictionary<string, object?>(_values, StringComparer.Ordinal) { [Row.VersionColumn] = Version })), cancellationToken);

    /// <inheritdoc/>
    public Task UpdateAsync(object values, CancellationToken cancellationToken) => DoAsync(
        () =>
        {
            foreach (var (column, value) in Row.Create(Table, Id, RowValues.From(values)).Values) _values[column] = value;
            _version++;
            return true;
        }, cancellationToken);

    /// <inheritdoc/>
    public Task DeleteAsync(CancellationToken cancellationToken) => DoAsync(() => IsDeleted = true, cancellationToken);

    /// <inheritdoc/>
    public Task LinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => DoAsync(
        () =>
        {
            var link = $"{relationship}/{id:D}";
            if (!_links.Contains(link)) _links.Add(link);
            return true;
        }, cancellationToken);

    /// <inheritdoc/>
    public Task UnlinkAsync(string relationship, Guid id, CancellationToken cancellationToken) => DoAsync(() => _links.Remove($"{relationship}/{id:D}"), cancellationToken);

    private Task<T> DoAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            // As the host answers when the row is gone.
            if (IsDeleted) throw new PortaqorException(ErrorCode.Denied, $"The row {Id} of {Table} does not exist any more.");
            return Task.FromResult(action());
        }
    }
}
