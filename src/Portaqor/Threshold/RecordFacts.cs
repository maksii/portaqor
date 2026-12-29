using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Only the result of the final, filtered existence query. The caller, roles, input and custom evaluators are checked
/// on every call. No handler columns or mutable call state enter this cache.
/// </summary>
internal sealed class RecordFacts(IApplicationConnection dataverse, TimeProvider time)
{
    // Bound the weight of large path filters too. Even the smallest grant costs 256 units.
    private readonly record struct Grant(Row? Row, int Weight);

    private readonly FactCache<Key, Grant> _rows = new(time, 12_800_000, grant => grant.Weight, async (keys, purpose, token) =>
    {
        // GetManyAsync only receives one contact, table and fitted filter at a time.
        var first = keys[0];
        var found = await ReadAsync(dataverse, first.Contact.Site.Environment, first.Table, first.Where, first.User,
            [.. keys.Select(key => key.Id)], purpose, token);
        return keys.ToDictionary(key => key, key => new Fact<Grant>(new Grant(found.GetValueOrDefault(key.Id), key.Weight), Keep: found.ContainsKey(key.Id)));
    });

    private static async Task<Dictionary<Guid, Row>> ReadAsync(IApplicationConnection connection, EnvironmentRuntime environment,
        TableInfo table, RowPredicate filter, MappedUser? user, HashSet<Guid> ids, DataversePurpose purpose, CancellationToken token)
    {
        var where = RowPredicate.AllOf(PathReader.In(table, ids), filter);
        var rows = user is not null
            ? await connection.FindMappedAsync(environment, user, table.Name, where, ids.Count, purpose, token)
            : await connection.FindRowsAsync(environment, table.Name, [], where, ids.Count, purpose, token);
        if (rows is null || rows.Any(row => !ids.Contains(row.Id)) || rows.DistinctBy(row => row.Id).Count() != rows.Count)
            throw new PortaqorException(ErrorCode.Failed, "Dataverse answered with other rows than the permission check asked for.");
        return rows.ToDictionary(row => row.Id);
    }

    public async Task<CheckedRow?> FindAsync(Caller caller, DataRules data, TableInfo table, RowAccess.Filtered access, Guid id, CancellationToken token)
    {
        var where = access.Where.Given(table.PrimaryKey, id);
        if (where is RowPredicate.NoRow) return null;
        var key = new Key(caller, data, table, where, id, (access as RowAccess.Mapped)?.User);
        var (grant, at) = await _rows.GetAsync(key, caller.MaxAge, caller.Purpose, token);
        return grant.Row is { } row ? new CheckedRow(table.Name, id, row.Values.GetValueOrDefault(Row.VersionColumn) as string ?? "", row, at, access) : null;
    }

    public async Task<IEnumerable<Guid>> VisibleAsync(Caller caller, DataRules data, TableInfo table, RowPredicate where, MappedUser? user, Guid[] ids, CancellationToken token)
    {
        // A fresh check must use the very same actor and predicate as a shared one.
        if (caller.MaxAge == TimeSpan.Zero)
            return (await ReadAsync(dataverse, caller.Environment, table, where, user, [.. ids], caller.Purpose, token)).Keys;

        var rows = await _rows.GetManyAsync([.. ids.Select(id => new Key(caller, data, table, where, id, user))], 500, caller.MaxAge, caller.Purpose, token);
        return rows.Values.Where(grant => grant.Row is not null).Select(grant => grant.Row!.Id);
    }

    public void ClearAll() => _rows.ClearAll();

    public void Clear(ContactKey contact) => _rows.ClearWhere(key => key.Contact == contact);

    public void Clear(SiteRuntime site) => _rows.ClearWhere(key => key.Contact.Site == site);

    public void Clear(EnvironmentRuntime environment, string table, Guid? id) =>
        _rows.ClearWhere(key => key.Contact.Site.Environment == environment &&
            ((key.Table.Name == table && (id is null || key.Id == id)) || DependsOn(key.Where, table)));

    private static bool DependsOn(RowPredicate where, string table) => where switch
    {
        RowPredicate.Exists link => link.Table == table || link.Through?.Table == table || DependsOn(link.Where, table),
        RowPredicate.And all => all.Items.Any(item => DependsOn(item, table)),
        RowPredicate.Or any => any.Items.Any(item => DependsOn(item, table)),
        _ => false,
    };

    // Rule text alone is insufficient. In particular a custom rule can return different record sets on different calls.
    private sealed class Key(Caller caller, DataRules data, TableInfo table, RowPredicate where, Guid id, MappedUser? user) : IEquatable<Key>
    {
        public ContactKey Contact { get; } = new(caller.Site, caller.ContactId!.Value);
        public TableInfo Table { get; } = table;
        public RowPredicate Where { get; } = where;
        public Guid Id { get; } = id;
        public MappedUser? User { get; } = user;
        public int Weight => 256 + Where.Key.Length + Rule.Length;
        private DataversePurpose Purpose { get; } = caller.Purpose;
        private Privilege Privileges { get; } = data.Required;
        private string Rule { get; } = data.Rule.ToString()!;

        public bool Equals(Key? other) => other is not null && Contact == other.Contact && Table.Name == other.Table.Name &&
            Id == other.Id && User == other.User && Purpose == other.Purpose && Privileges == other.Privileges && Rule == other.Rule && Where.Key == other.Where.Key;

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode() => HashCode.Combine(Contact, Table.Name, Id, User, Purpose, Privileges, Rule, Where.Key);
    }
}
