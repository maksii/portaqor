namespace Portaqor.Testing;

/// <summary>What a role or a table permission allows.</summary>
[Flags]
public enum Rights
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>See rows.</summary>
    Read = 1,

    /// <summary>Add rows.</summary>
    Create = 2,

    /// <summary>Change rows.</summary>
    Write = 4,

    /// <summary>Remove rows.</summary>
    Delete = 8,

    /// <summary>Attach this row to another.</summary>
    Append = 16,

    /// <summary>Let another row be attached to this one.</summary>
    AppendTo = 32,

    /// <summary>All of them.</summary>
    All = Read | Create | Write | Delete | Append | AppendTo,
}

/// <summary>A Dataverse security role. A change takes effect with the next request.</summary>
public sealed class SecurityRole
{
    private readonly FakeDataverse _dataverse;
    private readonly HashSet<string> _privileges = new(StringComparer.OrdinalIgnoreCase);

    internal SecurityRole(FakeDataverse dataverse, Guid id, string name, bool everything)
    {
        _dataverse = dataverse;
        Id = id;
        Name = name;
        Everything = everything;
    }

    /// <summary>ID of the row in <c>role</c>.</summary>
    public Guid Id { get; }

    /// <summary>Name of the role.</summary>
    public string Name { get; }

    internal bool Everything { get; }
    internal IReadOnlyCollection<string> Privileges => _privileges;

    /// <summary>Gives rights on tables.</summary>
    public SecurityRole Grant(Rights rights, params string[] tables) => Change(rights, tables, name => _privileges.Add(name));

    /// <summary>Takes rights on tables away.</summary>
    public SecurityRole Revoke(Rights rights, params string[] tables) => Change(rights, tables, name => _privileges.Remove(name));

    /// <summary>Gives privileges by their full name, such as <c>prvActOnBehalfOfAnotherUser</c>.</summary>
    public SecurityRole Grant(params string[] privileges)
    {
        lock (_dataverse.Store.Gate) _privileges.UnionWith(privileges);
        return this;
    }

    /// <summary>What an application user of Portaqor needs beside rights on tables: record filters, and what Dataverse asks for before it answers
    /// table definitions. The role <c>Portaqor Service</c> of the solution holds these.</summary>
    public SecurityRole GrantServiceUser() =>
        Grant("prvReadRecordFilter", "prvReadEntity", "prvReadAttribute", "prvReadRelationship", "prvReadAsyncOperation");

    /// <summary>What an application user needs on a site with enhanced authorization to act as the user of a contact, as the role
    /// <c>Portaqor Act For Contacts</c> of the solution holds it.</summary>
    public SecurityRole GrantActForContacts() => Grant("prvActOnBehalfOfAnotherUser", "prvPortalApplication");

    /// <summary>Takes privileges away by their full name.</summary>
    public SecurityRole Revoke(params string[] privileges)
    {
        lock (_dataverse.Store.Gate) _privileges.ExceptWith(privileges);
        return this;
    }

    private SecurityRole Change(Rights rights, string[] tables, Action<string> change)
    {
        lock (_dataverse.Store.Gate)
            foreach (var table in tables)
                foreach (var right in Enum.GetValues<Rights>().Where(r => r is not (Rights.None or Rights.All) && rights.HasFlag(r)))
                    change(Principal.PrivilegeName(right, _dataverse.Tables[table]));
        return this;
    }
}

/// <summary>An application that signs in to Dataverse.</summary>
/// <param name="Name">Name used in <see cref="DataverseRequest.Caller"/>.</param>
/// <param name="ClientId">Client ID.</param>
/// <param name="UserId">ID of its <c>systemuser</c> row.</param>
public sealed record DataverseApplication(string Name, Guid ClientId, Guid UserId);

/// <summary>Who a request runs as: an application, or a user it acts for. Then both must have a right.</summary>
internal sealed class Principal(FakeDataverse dataverse, Guid id, Principal? through)
{
    /// <summary>No role gives it unless it names it, also not the one of a System Administrator, who was seen to be refused without it.</summary>
    private const string PortalApplication = "prvPortalApplication";

    // Activity tables share a privilege name, but the same filter is compiled differently for each table.
    private readonly Dictionary<(TableModel, Rights), Func<DataverseRow, bool>> _reach = [];
    private HashSet<string>? _privileges;
    private bool _everything;

    /// <summary>What the generated roles give the user of a portal. Null for everybody else.</summary>
    private ILookup<string, PortalPrivilege>? _portal;

    public Guid Id { get; } = id;
    public Guid? ApplicationId => through?.Id;
    public bool IsPortalUser
    {
        get
        {
            Load();
            return _portal is not null;
        }
    }
    public int RoleCount { get; private set; }
    public int PrivilegeCount => Load().Count;

    public static string PrivilegeName(Rights right, TableModel table) => $"prv{right}{(table.PrivilegeName.Length > 0 ? table.PrivilegeName : table.SchemaName)}";

    public bool Has(string privilege)
    {
        var own = Load();
        return ((_everything && !privilege.Equals(PortalApplication, StringComparison.OrdinalIgnoreCase)) || own.Contains(privilege)) && through?.Has(privilege) != false;
    }

    public bool Has(Rights right, TableModel table)
    {
        // Microsoft documents no privileges for intersect tables.
        return table.IsIntersect || Has(PrivilegeName(right, table));
    }

    public void Demand(Rights right, TableModel table)
    {
        if (!Has(right, table)) throw DataverseError.MissingPrivilege(this, PrivilegeName(right, table), table.Name);
    }

    /// <summary>A role gives its rights for the whole organization. Those of a portal's user reach only the rows of their record filters.</summary>
    public bool May(Rights right, DataverseRow row)
    {
        if (row.Table.IsIntersect) return true;
        var key = (row.Table, right);
        if (!_reach.TryGetValue(key, out var reaches)) _reach[key] = reaches = Reach(right, row.Table);
        return reaches(row);
    }

    public void Demand(Rights right, DataverseRow row)
    {
        Demand(right, row.Table);
        if (!May(right, row)) throw DataverseError.MissingRight(this, $"{right}Access", row.Table.Name, row.Id);
    }

    /// <summary>A row as this user sees it: without the columns that column security keeps from the user of a portal.</summary>
    public DataverseRow Masked(DataverseRow row)
    {
        Load();
        if (_portal is null || !row.Table.Columns.Values.Any(column => column.Secured)) return row;
        return new DataverseRow(row.Table, row.Id, row.Version,
            row.Values.Where(value => !row.Table.Columns.TryGetValue(value.Key, out var column) || !column.Secured).ToDictionary(StringComparer.Ordinal));
    }

    /// <summary>Column security refuses the user of a portal a value for a protected column.</summary>
    public void DemandColumns(TableModel table, IEnumerable<string> columns)
    {
        Load();
        if (_portal is not null && columns.FirstOrDefault(name => table.Columns.TryGetValue(name, out var column) && column.Secured) is { } secured)
            throw new DataverseError(403, "0x8004f508", $"Caller user with Id '{Id}' does not have Update permissions to the secured attribute '{secured}' of '{table.Name}'.");
    }

    /// <summary>The row a lookup points to. Its existence was checked when the body was read.</summary>
    public DataverseRow Row(Reference reference) =>
        dataverse.Store.Find(reference.Table, reference.Id) ?? throw DataverseError.NotFound(reference.Table, reference.Id);

    private Func<DataverseRow, bool> Reach(Rights right, TableModel table)
    {
        var privilege = PrivilegeName(right, table);
        if (!Has(privilege)) return static _ => false;
        if (_portal is null) return static _ => true;
        var entries = _portal[privilege].ToList();
        if (entries.Exists(entry => entry.Depth == "Global")) return _ => true;
        var queries = entries.Where(entry => entry.Depth == "RecordFilter" && entry.RecordFilter is { } filter && dataverse.Store.Find("recordfilter", filter) is not null)
            .Select(entry => (string)dataverse.Store.Find("recordfilter", entry.RecordFilter!.Value)!["fetchxml"]!)
            .Select(text => PowerPagesSite.About(text, table).Replace("operator=\"eq-userid\"", $"operator=\"eq\" value=\"{Id}\"", StringComparison.Ordinal))
            .Select(text => new FetchXml(dataverse, new Principal(dataverse, dataverse.SystemUserId, null), table, text))
            .ToList();
        return row => queries.Exists(query => query.Matches(row));
    }

    private HashSet<string> Load()
    {
        if (_privileges is not null) return _privileges;
        _privileges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roles = dataverse.RolesOf(Id).ToList();
        RoleCount = roles.Count;
        foreach (var role in roles)
        {
            _everything |= role.Everything;
            _privileges.UnionWith(role.Privileges);
        }

        if (dataverse.Store.Find("systemuser", Id)?["systemmanagedusertype"] is 1)
        {
            var generated = dataverse.RoleIdsOf(Id).Where(dataverse.PortalPrivileges.ContainsKey).ToList();
            RoleCount += generated.Count;
            _portal = generated.SelectMany(role => dataverse.PortalPrivileges[role]).ToLookup(privilege => privilege.Name, StringComparer.OrdinalIgnoreCase);
            _privileges.UnionWith(_portal.Select(group => group.Key));
        }

        return _privileges;
    }
}
