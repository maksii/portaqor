using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Portaqor.Configuration;

namespace Portaqor.Threshold;

/// <summary>How Power Pages stores a site in Dataverse. It is detected and never configured.</summary>
internal enum SiteStorage
{
    /// <summary>Tables that start with <c>adx_</c>.</summary>
    Standard,

    /// <summary>JSON in <c>powerpagecomponent</c>.</summary>
    Enhanced,
}

/// <summary>Whose rows a table permission is about. The numbers are those of Power Pages.</summary>
internal enum PermissionScope
{
    Global = 756150000,
    Contact = 756150001,
    Account = 756150002,
    Parent = 756150003,
    Self = 756150004,

    /// <summary>A query of its own. Only Dataverse can evaluate it, so only a site with the Enhanced permission model has it.</summary>
    Custom = 756150005,
}

internal sealed record WebRole(Guid Id, string Name, bool IsActive, bool IsForSignedIn, bool IsForAnonymous)
{
    /// <summary>An unreadable role grants nothing, but its name still counts when checking for duplicates.</summary>
    public bool IsUnreadable { get; init; }

    /// <summary>The security role that Power Pages generated for it on a portal with enhanced authorization. Null: it gives nothing there.</summary>
    public Guid? SecurityRole { get; init; }
}

/// <summary>A table permission as stored, also an inactive one, so that a broken chain can be explained.</summary>
internal sealed record TablePermission
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required bool IsActive { get; init; }

    public string Table { get; init; } = "";

    public Privilege Privileges { get; init; }

    public PermissionScope Scope { get; init; }

    /// <summary>Schema name, for Contact, Account and Parent.</summary>
    public string? Relationship { get; init; }

    public Guid? Parent { get; init; }

    /// <summary>Stored role links. A child inherits the root roles even when it still has links of its own.</summary>
    public FrozenSet<Guid> Roles { get; init; } = [];

    /// <summary>The query of <see cref="PermissionScope.Custom"/>.</summary>
    public string? Query { get; init; }

    /// <summary>Columns of the table that <see cref="Query"/> compares. Null when it cannot be read.</summary>
    public FrozenSet<string>? QueryColumns { get; init; }

    /// <summary>The query joins other tables. Hosted portals leave the joins out, so Portaqor refuses its table.</summary>
    public bool QueryJoins { get; init; }

    /// <summary>Why it cannot be understood. It then grants nothing, and no chain goes through it.</summary>
    public string? Fault { get; init; }

    public bool Counts => IsActive && Fault is null;
}

/// <summary>Web roles, table permissions and permission model of one site at one time. Immutable.</summary>
internal sealed class SiteModel
{
    private readonly FrozenDictionary<string, TablePermission[]> _byTable;
    private readonly FrozenSet<string> _repeatedNames;
    private readonly FrozenDictionary<string, Guid> _rolesByName;

    // Both inputs are immutable snapshots. A refresh of either one must resolve the roles again.
    // Evicting a contact releases its entry even if this site model stays warm.
    private readonly ConditionalWeakTable<ContactFacts, ContactRoles> _contactRoles = [];
    private readonly ConditionalWeakTable<TablePermission, BaselineCompiler.PermissionPath> _paths = [];
    private readonly ContactRoles _signedIn;
    private static readonly ContactRoles Inactive = new([], []);

    internal sealed record ContactRoles(FrozenSet<Guid> Ids, IReadOnlyList<string> Names);

    public SiteModel(SiteRuntime site, SiteStorage storage, string? refusal, IReadOnlyCollection<WebRole> roles, IReadOnlyCollection<TablePermission> permissions, bool isOnlyEnhancedSite)
    {
        Site = site;
        Storage = storage;
        Refusal = refusal;
        Roles = roles.ToFrozenDictionary(role => role.Id);
        Permissions = permissions.ToFrozenDictionary(permission => permission.Id);
        IsOnlyEnhancedSite = isOnlyEnhancedSite;
        SignedInRoles = roles.Where(role => role is { IsActive: true, IsForSignedIn: true, IsUnreadable: false }).Select(role => role.Id).ToFrozenSet();
        _byTable = permissions.Where(permission => permission.Counts).GroupBy(permission => permission.Table)
            .ToFrozenDictionary(group => group.Key, group => group.OrderBy(permission => permission.Id).ToArray(), StringComparer.Ordinal);
        _repeatedNames = roles.Where(role => role.IsActive).GroupBy(role => Normalize(role.Name)).Where(group => group.Count() > 1).Select(group => group.Key).ToFrozenSet(StringComparer.Ordinal);
        _rolesByName = roles.Where(role => role.IsActive && !role.IsUnreadable && !string.IsNullOrWhiteSpace(role.Name) && !_repeatedNames.Contains(Normalize(role.Name)))
            .ToFrozenDictionary(role => role.Name, role => role.Id, StringComparer.Ordinal);
        _signedIn = new(SignedInRoles, NamesOf(SignedInRoles));
        (ChainFaults, ChildRoleWarnings, MissingSecurityRoles) = ReviewChains();
        TooWideTables = FindTooWideTables();
        Version = Hash();
    }

    public SiteRuntime Site { get; }

    public SiteStorage Storage { get; }

    /// <summary>Why the baseline is refused on this site: the portal has another permission model than the configuration, or it is being switched.</summary>
    public string? Refusal { get; }

    public FrozenDictionary<Guid, WebRole> Roles { get; }

    public FrozenDictionary<Guid, TablePermission> Permissions { get; }

    /// <summary>Active roles that every signed-in contact has without a link.</summary>
    public FrozenSet<Guid> SignedInRoles { get; }

    /// <summary>The only site of the environment with enhanced authorization. Only then a mapping without a site can count.</summary>
    public bool IsOnlyEnhancedSite { get; }

    /// <summary>
    /// Tables with a Custom permission whose query joins other tables or cannot be read, and those below them, with the name of that permission.
    /// Hosted sites drop the joins, which can give every row, so the baseline is refused for them.
    /// </summary>
    public FrozenDictionary<string, string> TooWideTables { get; }

    /// <summary>Broken active permission chains, keyed by their leaf. Advice must refuse when any chain is broken.</summary>
    public FrozenDictionary<Guid, string> ChainFaults { get; }

    /// <summary>One advisory per child and root table pair, shared by the check command and staff notices.</summary>
    public IReadOnlyList<(string Table, string Text)> ChildRoleWarnings { get; }

    /// <summary>Only root roles grant access. A missing security role also affects all the tables reached through its children.</summary>
    public IReadOnlyList<(WebRole Role, string[] Tables)> MissingSecurityRoles { get; }

    /// <summary>Changes with every role and permission. For the record of a decision.</summary>
    public string Version { get; }

    /// <summary>Names of active roles that exist more than once, without regard to case and spaces. They count for nobody.</summary>
    public IReadOnlyCollection<string> RepeatedNames => _repeatedNames;

    /// <summary>Permissions that count, on this table.</summary>
    public IReadOnlyList<TablePermission> On(string table) => _byTable.TryGetValue(table, out var permissions) ? permissions : [];

    /// <summary>Reuse the verified links for this model only. A caller's roles never enter the path.</summary>
    public BaselineCompiler.PermissionPath PathOf(TablePermission leaf) =>
        _paths.GetOrAdd(leaf, static (permission, model) => BaselineCompiler.Trace(model, permission), this);

    public ContactRoles Resolve(ContactFacts contact)
    {
        if (!contact.IsActive) return Inactive;
        if (contact.AssignedRoles.Count == 0) return _signedIn;
        return _contactRoles.GetOrAdd(contact, static (facts, model) =>
        {
            var ids = model.RolesOf(facts.AssignedRoles);
            return new ContactRoles(ids, model.NamesOf(ids));
        }, this);
    }

    /// <summary>The roles that count for a contact: assigned directly and active, or for everybody who is signed in.</summary>
    public FrozenSet<Guid> RolesOf(IReadOnlyCollection<Guid> assigned) =>
        assigned.Count == 0 ? SignedInRoles
            : assigned.Where(id => Roles.TryGetValue(id, out var role) && role.IsActive && !role.IsUnreadable && (role.IsForSignedIn || !role.IsForAnonymous)).Concat(SignedInRoles).ToFrozenSet();

    /// <summary>Expose only names that can identify one role, including for delivery of messages by role.</summary>
    public IReadOnlyList<string> NamesOf(IReadOnlyCollection<Guid> roles) =>
        [.. roles.Select(id => Roles[id].Name).Where(_rolesByName.ContainsKey).Order(StringComparer.Ordinal)];

    /// <summary>True when one of the roles has exactly this name and no other active role is called alike.</summary>
    public bool HasRole(IReadOnlyCollection<Guid> roles, string name) => _rolesByName.TryGetValue(name, out var id) && roles.Contains(id);

    private static string Normalize(string name) => name.Trim().ToUpperInvariant();

    private (FrozenDictionary<Guid, string>, IReadOnlyList<(string, string)>, IReadOnlyList<(WebRole, string[])>) ReviewChains()
    {
        var missing = MissingRoles();

        Dictionary<Guid, string> faults = [];
        HashSet<(string Child, string Root)> differences = [];
        foreach (var permission in Permissions.Values)
        {
            if (!permission.Counts) continue;
            var (root, fault) = InspectChain(permission);
            if (fault is not null) faults.Add(permission.Id, fault);
            if (root is null) continue;
            if (missing.Count > 0) RecordAffectedTables(missing, root, permission.Table);
            if (permission.Scope is PermissionScope.Parent && permission.Roles.Count > 0 && !permission.Roles.SetEquals(root.Roles))
                differences.Add((permission.Table, root.Table));
        }

        // Do not include role names, IDs or free text from the portal.
        var policy = Site.Settings.RequireChildPermissionRoles
            ? "RequireChildPermissionRoles also requires a matching role on each child that lists roles."
            : "The child inherits the root's web roles. Edit the roles on the root permission.";
        var warnings = differences.OrderBy(pair => pair.Child, StringComparer.Ordinal).ThenBy(pair => pair.Root, StringComparer.Ordinal)
            .Select(pair => (pair.Child, $"The child permission on '{pair.Child}' lists different web roles from the root permission on '{pair.Root}'. {policy}"));
        var affected = missing.Where(pair => pair.Value.Count > 0).OrderBy(pair => pair.Key).Select(pair => (Roles[pair.Key], pair.Value.ToArray()));
        return (faults.ToFrozenDictionary(), [.. warnings], [.. affected]);
    }

    private Dictionary<Guid, HashSet<string>> MissingRoles()
    {
        if (Site.Model is not PermissionModel.Enhanced) return [];
        return Roles.Values.Where(role => role is { IsActive: true, IsForAnonymous: false, SecurityRole: null })
            .ToDictionary(role => role.Id, _ => new HashSet<string>(StringComparer.Ordinal));
    }

    private static void RecordAffectedTables(Dictionary<Guid, HashSet<string>> missing, TablePermission root, string table)
    {
        foreach (var id in root.Roles)
        {
            if (missing.TryGetValue(id, out var tables)) tables.Add(table);
        }
    }

    private (TablePermission? Root, string? Fault) InspectChain(TablePermission leaf)
    {
        Span<Guid> seen = stackalloc Guid[BaselineCompiler.MostLevels];
        var depth = 0;
        var current = leaf;
        while (true)
        {
            if (seen[..depth].Contains(current.Id)) return (null, "its parents form a circle.");
            if (depth == seen.Length) return (null, $"it has more than {seen.Length} levels.");
            seen[depth++] = current.Id;
            if (current.Scope is not PermissionScope.Parent) break;
            if (current.Parent is not { } id || !Permissions.TryGetValue(id, out var parent)) return (null, $"the parent of '{current.Name}' does not exist on this site.");
            if (!parent.IsActive) return (null, $"its parent '{parent.Name}' is inactive.");
            if (parent.Fault is not null) return (null, $"its parent '{parent.Name}' is ignored.");
            current = parent;
        }

        return current.Roles.Count == 0 ? (null, $"'{current.Name}' has no web role.") : (current, null);
    }

    private FrozenDictionary<string, string> FindTooWideTables()
    {
        static bool TooWide(TablePermission permission) => permission.Scope is PermissionScope.Custom && (permission.QueryColumns is null || permission.QueryJoins);

        if (!Permissions.Values.Any(TooWide)) return FrozenDictionary<string, string>.Empty;
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var permission in Permissions.Values.Where(permission => permission.Counts))
        {
            var seen = new HashSet<Guid>();
            for (var current = permission; current is not null && seen.Add(current.Id); current = current.Parent is { } parent ? Permissions.GetValueOrDefault(parent) : null)
            {
                if (TooWide(current)) tables.TryAdd(permission.Table, current.Name);
                if (current.Scope is not PermissionScope.Parent) break;
            }
        }

        return tables.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private string Hash()
    {
        var text = new StringBuilder();
        foreach (var role in Roles.Values.OrderBy(role => role.Id)) text.Append(role).Append('\n');
        foreach (var permission in Permissions.Values.OrderBy(permission => permission.Id))
            text.Append(permission with { Roles = [], QueryColumns = null }).Append(string.Join(',', permission.Roles.Order())).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 4));
    }
}
