namespace Portaqor.Testing;

/// <summary>One stored row at one version. A change makes a new object, so a row in hand never changes.</summary>
public sealed class DataverseRow
{
    private readonly Dictionary<string, object?> _values;

    internal DataverseRow(TableModel table, Guid id, long version, Dictionary<string, object?> values)
    {
        Table = table;
        Id = id;
        Version = version;
        _values = values;
    }

    /// <summary>The table.</summary>
    public TableModel Table { get; }

    /// <summary>The primary key.</summary>
    public Guid Id { get; }

    /// <summary>The row version. It rises with every change in the organization.</summary>
    public long Version { get; }

    /// <summary>The row version as the Web API writes it.</summary>
    public string ETag => $"W/\"{Version}\"";

    /// <summary>All filled columns by logical name.</summary>
    public IReadOnlyDictionary<string, object?> Values => _values;

    /// <summary>One value by logical name, or null.</summary>
    public object? this[string column] =>
        column == Table.Id ? (Id == Guid.Empty ? null : Id) : column == "versionnumber" ? Version : _values.GetValueOrDefault(column);

    /// <summary>The ID a lookup column points to, or null.</summary>
    public Guid? LookupId(string column) => this[column] switch { Reference r => r.Id, Guid id => id, _ => null };

    internal Dictionary<string, object?> Copy() => new(_values, StringComparer.Ordinal);
}

internal sealed record Tombstone(string Table, Guid Id, long Version);

/// <summary>All rows of one organization. Every member is called while <see cref="Gate"/> is held.</summary>
internal sealed class Store
{
    private sealed class Rows
    {
        public readonly Dictionary<Guid, DataverseRow> ById = [];
        public readonly Dictionary<string, Dictionary<Guid, List<DataverseRow>>> ByReference = [];
        public int PeakCount;
    }

    private readonly Dictionary<string, Rows> _tables = new(StringComparer.Ordinal);
    private Stack<Action>? _undo;
    private readonly List<Action> _afterCommit = [];

    public Lock Gate { get; } = new();
    public long Version { get; private set; }

    /// <summary>Told after every change that is kept. It must not wait.</summary>
    public event Action? Changed;

    public List<Tombstone> Deleted { get; } = [];

    public IReadOnlyCollection<DataverseRow> All(string table) => _tables.TryGetValue(table, out var rows) ? rows.ById.Values : [];

    public DataverseRow? Find(string table, Guid id) => _tables.TryGetValue(table, out var rows) ? rows.ById.GetValueOrDefault(id) : null;

    /// <summary>Rows whose ID or lookup column holds <paramref name="id"/>.</summary>
    public IReadOnlyList<DataverseRow> Where(TableModel table, string column, Guid id)
    {
        if (!_tables.TryGetValue(table.Name, out var rows)) return [];
        if (column == table.Id) return rows.ById.TryGetValue(id, out var row) ? [row] : [];
        if (!rows.ByReference.TryGetValue(column, out var index))
        {
            rows.ByReference[column] = index = [];
            foreach (var row in rows.ById.Values) Index(row, column, index);
        }
        return index.TryGetValue(id, out var found) ? found : [];
    }

    private static void Index(DataverseRow row, string column, Dictionary<Guid, List<DataverseRow>> index)
    {
        if (row.LookupId(column) is { } key) (index.TryGetValue(key, out var list) ? list : index[key] = []).Add(row);
    }

    public DataverseRow Put(TableModel table, Guid id, Dictionary<string, object?> values)
    {
        if (!_tables.TryGetValue(table.Name, out var rows)) _tables[table.Name] = rows = new Rows();
        var before = rows.ById.GetValueOrDefault(id);
        var row = new DataverseRow(table, id, ++Version, values);
        AfterCommit(() => Changed?.Invoke());
        rows.ById[id] = row;
        // Adding a link checks the index for duplicates. Extend it only on an append, as a deleted
        // dictionary entry can be reused before existing rows, changing the order of the matches.
        if (rows.ById.Count > rows.PeakCount)
        {
            rows.PeakCount = rows.ById.Count;
            foreach (var (column, index) in rows.ByReference) Index(row, column, index);
        }
        else rows.ByReference.Clear();
        _undo?.Push(() =>
        {
            if (before is null) rows.ById.Remove(id);
            else rows.ById[id] = before;
            rows.ByReference.Clear();
        });
        return row;
    }

    public void Remove(DataverseRow row)
    {
        var rows = _tables[row.Table.Name];
        rows.ById.Remove(row.Id);
        rows.ByReference.Clear();
        var tombstone = new Tombstone(row.Table.Name, row.Id, ++Version);
        Deleted.Add(tombstone);
        AfterCommit(() => Changed?.Invoke());
        _undo?.Push(() =>
        {
            rows.ById[row.Id] = row;
            rows.ByReference.Clear();
            Deleted.Remove(tombstone);
        });
    }

    /// <summary>Runs an action when the current work is kept, or at once when there is none.</summary>
    public void AfterCommit(Action action)
    {
        if (_undo is null) action();
        else _afterCommit.Add(action);
    }

    /// <summary>Runs work that happens completely or not at all.</summary>
    public T Atomic<T>(Func<T> work, Func<T, bool> succeeded)
    {
        if (_undo is not null) return work();
        _undo = new Stack<Action>();
        var keep = false;
        try
        {
            var result = work();
            keep = succeeded(result);
            return result;
        }
        finally
        {
            var undo = _undo;
            _undo = null;
            foreach (var action in keep ? _afterCommit : (IEnumerable<Action>)undo) action();
            _afterCommit.Clear();
        }
    }
}
