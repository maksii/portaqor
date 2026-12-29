using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Only the result of the final, filtered existence query. The caller, roles, input and custom evaluators are checked
/// on every call. No handler columns or mutable call state enter this cache.
/// </summary>
internal sealed class RecordFacts
{
    // Bound the weight of large path filters too. Even the smallest grant costs 256 units.
    private readonly record struct Grant(Row? Row, int Weight, MappedCheck Rights = MappedCheck.Unchecked);

    internal enum MappedCheck { Unchecked, Allowed, Denied, UseStoredFilters }

    internal readonly record struct RecordRead(CheckedRow? Row, MappedCheck Rights = MappedCheck.Unchecked);

    private readonly IApplicationConnection _dataverse;
    private readonly FactCache<Key, Grant> _rows;
    private readonly Dictionary<ContactKey, HashSet<Key>> _contacts = [];
    // A null ID is a dependency through a join. A change to any row of that table can affect the filter.
    private readonly Dictionary<(EnvironmentRuntime Environment, string Table, Guid? Id), HashSet<Key>> _dependencies = [];

    public RecordFacts(IApplicationConnection dataverse, TimeProvider time)
    {
        _dataverse = dataverse;
        _rows = new(time, 12_800_000, grant => grant.Weight, LoadAsync, Index);
    }

    private async Task<IReadOnlyDictionary<Key, Fact<Grant>>> LoadAsync(
        IReadOnlyList<Key> keys, DataversePurpose purpose, CancellationToken token)
    {
        // GetManyAsync only receives one contact, table and fitted filter at a time.
        var first = keys[0];
        var found = await ReadAsync(first.Contact.Site.Environment, first.Table, first.Where, first.User,
            [.. keys.Select(key => key.Id)], purpose, token);
        if (first.CheckRights && found.TryGetValue(first.Id, out var row))
        {
            // Only a named operation can ask this question, so there is exactly one key. Check both parts
            // inside the same load so an invalidation during either request discards the entire answer.
            var rights = await _dataverse.MappedRightsAsync(first.Contact.Site.Environment, first.User!, first.Table, first.Id, purpose, token);
            var outcome = first.Check(rights);
            return new Dictionary<Key, Fact<Grant>>
            {
                [first] = new(new Grant(row, first.Weight, outcome), Keep: outcome is MappedCheck.Allowed),
            };
        }

        return keys.ToDictionary(key => key, key => new Fact<Grant>(new Grant(found.GetValueOrDefault(key.Id), key.Weight), Keep: found.ContainsKey(key.Id)));
    }

    private async Task<Dictionary<Guid, Row>> ReadAsync(EnvironmentRuntime environment,
        TableInfo table, RowPredicate filter, MappedUser? user, HashSet<Guid> ids, DataversePurpose purpose, CancellationToken token)
    {
        var where = RowPredicate.AllOf(PathReader.In(table, ids), filter);
        var rows = user is not null
            ? await _dataverse.FindMappedAsync(environment, user, table.Name, where, ids.Count, purpose, token)
            : await _dataverse.FindRowsAsync(environment, table.Name, [], where, ids.Count, purpose, token);
        if (rows is null || rows.Any(row => !ids.Contains(row.Id)) || rows.DistinctBy(row => row.Id).Count() != rows.Count)
            throw new PortaqorException(ErrorCode.Failed, "Dataverse answered with other rows than the permission check asked for.");
        return rows.ToDictionary(row => row.Id);
    }

    public async ValueTask<RecordRead> FindAsync(Caller caller, DataRules data, TableInfo table, RowAccess.Filtered access, Guid id, bool shareRights, CancellationToken token)
    {
        var where = access.Where.Given(table.PrimaryKey, id);
        if (where is RowPredicate.NoRow) return default;
        var key = new Key(caller, data, table, where, id, (access as RowAccess.Mapped)?.User, shareRights);
        var (grant, at) = await _rows.GetAsync(key, caller.RecordAge(data), caller.Purpose, token);
        if (grant.Row is not { } row) return default;
        return new RecordRead(new CheckedRow(table.Name, id, row.Values.GetValueOrDefault(Row.VersionColumn) as string ?? "", row, at, access), grant.Rights);
    }

    public async Task<IEnumerable<Guid>> VisibleAsync(Caller caller, DataRules data, TableInfo table, RowPredicate where, MappedUser? user, Guid[] ids, CancellationToken token)
    {
        // A fresh check must use the very same actor and predicate as a shared one.
        var age = caller.RecordAge(data);
        if (age == TimeSpan.Zero)
            return (await ReadAsync(caller.Environment, table, where, user, [.. ids], caller.Purpose, token)).Keys;

        if (ids is [var only])
        {
            var key = new Key(caller, data, table, where, only, user);
            var (grant, _) = await _rows.GetAsync(key, age, caller.Purpose, token);
            return grant.Row is null ? [] : ids;
        }

        var rows = await _rows.GetManyAsync([.. ids.Select(id => new Key(caller, data, table, where, id, user))], 500, age, caller.Purpose, token);
        return rows.Values.Where(grant => grant.Row is not null).Select(grant => grant.Row!.Id);
    }

    public void ClearAll() => _rows.ClearAll();

    public void Clear(ContactKey contact) => _rows.ClearIndexed(_contacts, contact);

    public void Clear(SiteRuntime site) => _rows.ForgetGroups(_contacts, key => key.Site == site);

    public void Clear(EnvironmentRuntime environment) => _rows.ForgetGroups(_contacts, key => key.Site.Environment == environment);

    public void Clear(EnvironmentRuntime environment, string table, Guid? id)
    {
        if (id.HasValue) _rows.ClearIndexed(_dependencies, (environment, table, id));
        else _rows.ForgetGroups(_dependencies, group => group.Environment == environment && group.Table == table && group.Id.HasValue);
        _rows.ForgetIndexed(_dependencies, (environment, table, null));
    }

    // Keep indexes for the lifetime of the entry, including loads. Trimming, negative answers and cancellation
    // all remove their keys. No cache hit or incoming write has to walk the predicate tree.
    private void Index(Key key, bool add)
    {
        Set(_contacts, key.Contact, key, add);
        Set(_dependencies, (key.Contact.Site.Environment, key.Table.Name, key.Id), key, add);
        Links(key.Where);

        void Links(RowPredicate where)
        {
            switch (where)
            {
                case RowPredicate.Exists link:
                    Set(_dependencies, (key.Contact.Site.Environment, link.Table, null), key, add);
                    if (link.Through is { } through) Set(_dependencies, (key.Contact.Site.Environment, through.Table, null), key, add);
                    Links(link.Where);
                    break;
                case RowPredicate.And all:
                    foreach (var item in all.Items) Links(item);
                    break;
                case RowPredicate.Or any:
                    foreach (var item in any.Items) Links(item);
                    break;
                case RowPredicate.AsStored stored:
                    Links(stored.Where);
                    break;
            }
        }

        static void Set<T>(Dictionary<T, HashSet<Key>> index, T group, Key key, bool add) where T : notnull
        {
            if (add)
            {
                if (!index.TryGetValue(group, out var keys)) index.Add(group, keys = []);
                keys.Add(key);
            }
            else if (index.TryGetValue(group, out var keys) && keys.Remove(key) && keys.Count == 0) index.Remove(group);
        }
    }

    // Rule text alone is insufficient. In particular a custom rule can return different record sets on different calls.
    private sealed class Key : IEquatable<Key>
    {
        private readonly int _hash;

        public Key(Caller caller, DataRules data, TableInfo table, RowPredicate where, Guid id, MappedUser? user, bool shareRights = false)
        {
            Contact = new(caller.Site, caller.ContactId!.Value);
            Table = table;
            Where = where;
            Id = id;
            User = user;
            Purpose = caller.Purpose;
            Privileges = data.Required;
            CheckRights = shareRights && user is not null && (Privileges & ~Privilege.Read) != Privilege.None;
            Rule = data.Rule.Description;
            _hash = HashCode.Combine(Contact, Table.Name, Id, User, Purpose, Privileges, Rule, Where.Key);
        }

        public ContactKey Contact { get; }
        public TableInfo Table { get; }
        public RowPredicate Where { get; }
        public Guid Id { get; }
        public MappedUser? User { get; }
        public int Weight => 256 + Where.Key.Length + Rule.Length;
        private DataversePurpose Purpose { get; }
        public bool CheckRights { get; }
        private Privilege Privileges { get; }
        private string Rule { get; }

        public MappedCheck Check(Privilege? rights)
        {
            if (rights is null) return MappedCheck.UseStoredFilters;
            var needed = Privileges & ~Privilege.Read;
            return (rights & needed) == needed ? MappedCheck.Allowed : MappedCheck.Denied;
        }

        public bool Equals(Key? other) => other is not null && Contact == other.Contact && Table.Name == other.Table.Name &&
            Id == other.Id && User == other.User && Purpose == other.Purpose && CheckRights == other.CheckRights && Privileges == other.Privileges && Rule == other.Rule && Where.Key == other.Where.Key;

        public override bool Equals(object? obj) => Equals(obj as Key);

        public override int GetHashCode() => _hash;
    }
}
