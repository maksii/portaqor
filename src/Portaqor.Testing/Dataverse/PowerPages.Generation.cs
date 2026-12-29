using System.Security;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Portaqor.Testing;

/// <summary>
/// What Power Pages generates on a portal with enhanced authorization, in the shapes that a real portal was seen to store: one security role for each
/// web role, one record filter for each table privilege with all permissions joined by "or", and the roles of each mapped user. It happens before the
/// next request after a change, unless <see cref="Lagging"/> is set.
/// </summary>
public sealed partial class PowerPagesSite
{
    private const string Mappings = "powerpagesusermapping";
    private long _generated = -1;

    /// <summary>A portal generates after a while, and not always completely. True keeps what was generated last.</summary>
    internal bool Lagging { get; set; }

    /// <summary>ID of the security role that Power Pages generates for a web role.</summary>
    internal Guid SecurityRoleOf(Guid webRole) => StableId.For($"portal-web-role/{WebsiteId}/{webRole}");

    /// <summary>ID of the <c>recordfilter</c> row of one privilege of a web role.</summary>
    internal Guid RecordFilterOf(Guid webRole, Rights right, string table) =>
        FilterId(SecurityRoleOf(webRole), Principal.PrivilegeName(right, _d.Tables[table]));

    private static Guid FilterId(Guid securityRole, string privilege) => StableId.For($"recordfilter/{securityRole}/{privilege}");

    /// <summary>Stores a privilege as given, until the next generation. Null as <paramref name="depth"/> removes it.</summary>
    internal void SetPrivilege(Guid webRole, Rights right, string table, string? depth, Guid? recordFilter = null)
    {
        _d.Generate();
        lock (_d.Store.Gate)
        {
            var name = Principal.PrivilegeName(right, _d.Tables[table]);
            var role = SecurityRoleOf(webRole);
            var list = _d.PortalPrivileges.GetValueOrDefault(role)?.Where(entry => entry.Name != name).ToList() ?? [];
            if (depth is not null) list.Add(new PortalPrivilege(name, depth, recordFilter));
            _d.PortalPrivileges[role] = list;
        }
    }

    /// <summary>
    /// The rows that the stored filters of the user's roles select, evaluated by the query engine of the fake Dataverse itself: a second way to say
    /// what Portaqor should read out of them. Without <paramref name="withoutCondition"/>, a grant that has no condition selects nothing.
    /// </summary>
    internal IReadOnlySet<Guid> SelectedByStoredFilters(Guid user, Rights right, string table, bool withoutCondition = true)
    {
        _d.Generate();
        lock (_d.Store.Gate)
        {
            var model = _d.Tables[table];
            var name = Principal.PrivilegeName(right, model);
            var entries = _d.Store.Where(_d.Tables["systemuserroles"], "systemuserid", user)
                .SelectMany(row => _d.PortalPrivileges.GetValueOrDefault((Guid)row["roleid"]!) ?? []).Where(entry => entry.Name == name).ToList();
            var rows = _d.Rows(table);
            if (withoutCondition && entries.Any(entry => entry.Depth == "Global")) return rows.Select(row => row.Id).ToHashSet();
            var queries = entries.Where(entry => entry.Depth != "Global").Select(entry => (string)_d.Store.Find("recordfilter", entry.RecordFilter!.Value)!["fetchxml"]!)
                .Where(text => withoutCondition || text.Contains("<condition", StringComparison.Ordinal) || text.Contains("<link-entity", StringComparison.Ordinal))
                .Select(text => About(text, model))
                .Select(text => new FetchXml(_d, new Principal(_d, _d.SystemUserId, null), model, text!.Replace("operator=\"eq-userid\"", $"operator=\"eq\" value=\"{user}\"", StringComparison.Ordinal), isLimited: false))
                .ToList();
            return rows.Where(row => queries.Any(query => query.Matches(_d.Store.Find(table, row.Id)!))).Select(row => row.Id).ToHashSet();
        }
    }

    /// <summary>A stored filter asked of its table. A query about activities, asked of one activity table: a part is about its kind or gives nothing of it.</summary>
    internal static string About(string fetchXml, TableModel table)
    {
        if (!table.IsActivity) return fetchXml;
        var code = Metadata.TypeCodeOf(table.Name);
        var query = fetchXml.Replace("<entity name=\"activitypointer\"", $"<entity name=\"{table.Name}\"", StringComparison.Ordinal);
        return ActivityTypeCondition().Replace(query, kind =>
            $"attribute=\"{table.Id}\" operator=\"{(int.Parse(kind.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) == code ? "not-null" : "null")}\"");
    }

    [GeneratedRegex("attribute=\"activitytypecode\" operator=\"eq\" value=\"([0-9]+)\"", RegexOptions.CultureInvariant, 250)]
    private static partial Regex ActivityTypeCondition();

    internal void Generate()
    {
        if (Model != DataModel.Enhanced || Lagging || _generated == _d.Store.Version) return;
        // Only a portal with enhanced authorization switched on generates anything.
        if (_d.Store.Find("powerpagesite", WebsiteId)?["enhancedauthorization"] is not 3) return;
        var model = Load();
        var (_, permissions, roles) = model;
        // All roles use the same permission chains. Keep their order, including for shared activity filters.
        var chains = model.Chains.Where(ParentsReadable).ToDictionary(chain => chain[0].Id, chain => new GeneratedFilter(chain));
        var byRight = RightFields.Select(field =>
        {
            var groups = permissions.Where(leaf => leaf.Active && leaf.Table is not null && leaf.Rights.HasFlag(field.Right)).ToLookup(leaf => leaf.Table!);
            // Every generated role reads the own contact and the own account, without any table permission.
            var tables = groups.Select(group => group.Key).Union(field.Right == Rights.Read ? ["contact", "account"] : []).ToArray();
            return (field.Right, Groups: groups, Tables: tables);
        }).ToArray();
        var securityRoles = roles.Keys.ToDictionary(webRole => webRole, SecurityRoleOf);
        foreach (var (webRole, securityRole) in securityRoles)
        {
            var privileges = new List<PortalPrivilege>();
            foreach (var group in byRight)
                if (group.Tables.Length != 0) AddPrivileges(privileges, webRole, securityRole, group, chains);
            _d.PortalPrivileges[securityRole] = privileges;
        }

        AssignRoles(roles, securityRoles);
        _generated = _d.Store.Version;
    }

    private void AddPrivileges(List<PortalPrivilege> privileges, Guid webRole, Guid securityRole,
        (Rights Right, ILookup<string, Rule> Groups, string[] Tables) group, Dictionary<Guid, GeneratedFilter> chains)
    {
        var (right, groups, tables) = group;
        // Activity tables share one privilege, so their filters are one query.
        var activities = new List<(TableModel Table, string Filter)>();
        foreach (var name in tables)
        {
            if (!_d.Tables.TryGetValue(name, out var table)) continue;
            var (everything, branches) = Filters(webRole, right, name, groups[name], chains);
            if (!everything && branches.Count == 0) continue;
            if (table.IsActivity)
            {
                AddActivityFilters(activities, table, everything, branches);
                continue;
            }

            privileges.Add(Store(securityRole, right, table, FilterText(table, everything, branches)));
        }

        if (activities.Count > 0)
            privileges.Add(Store(securityRole, right, activities[0].Table,
                $"""<fetch mapping="logical"><entity name="activitypointer"><filter type="and"><filter type="or">{string.Concat(activities.Select(entry => entry.Filter))}</filter></filter></entity></fetch>"""));
    }

    private static string FilterText(TableModel table, bool everything, List<string> branches)
    {
        if (everything) return $"""<fetch mapping="logical"><entity name="{table.Name}" /></fetch>""";
        // Join the wrapper and branches once. A large filter can otherwise need two equally large strings.
        branches.Insert(0, $"""<fetch mapping="logical"><entity name="{table.Name}"><filter type="and"><filter type="or">""");
        branches.Add("</filter></filter></entity></fetch>");
        return string.Concat(branches);
    }

    private static void AddActivityFilters(List<(TableModel Table, string Filter)> activities, TableModel table, bool everything, List<string> branches)
    {
        var kind = $"""<condition attribute="activitytypecode" operator="eq" value="{Metadata.TypeCodeOf(table.Name)}" />""";
        foreach (var branch in everything ? [""] : branches) activities.Add((table, $"""<filter type="and">{kind}{branch}</filter>"""));
    }

    private (bool Everything, List<string> Branches) Filters(Guid webRole, Rights right, string name, IEnumerable<Rule> leaves,
        Dictionary<Guid, GeneratedFilter> chains)
    {
        var everything = false;
        var branches = new List<string>();
        if (right == Rights.Read && name == "contact") branches.Add(Own("contact", "contactid", "any"));
        if (right == Rights.Read && name == "account") branches.Add(Link("contact", "parentcustomerid", "accountid", "any", Own("contact", "contactid", "inner")));
        foreach (var leaf in leaves)
        {
            if (!chains.TryGetValue(leaf.Id, out var filter)) continue;
            var branch = filter.For(this, webRole);
            everything |= branch == "";
            if (!string.IsNullOrEmpty(branch)) branches.Add(branch);
        }

        // The right to create was never seen with a filter.
        everything |= right == Rights.Create && branches.Count > 0;
        return (everything, branches);
    }

    private PortalPrivilege Store(Guid securityRole, Rights right, TableModel table, string fetchXml)
    {
        var name = Principal.PrivilegeName(right, table);
        var id = FilterId(securityRole, name);
        if (_d.Store.Find("recordfilter", id) is not { } row) _d.Add("recordfilter", id, new { fetchxml = fetchXml, uniquename = $"Pages_{id}" });
        else if (row["fetchxml"] as string != fetchXml) _d.Update("recordfilter", id, new { fetchxml = fetchXml });
        return new PortalPrivilege(name, "RecordFilter", id);
    }

    private void AssignRoles(Dictionary<Guid, (bool Active, bool Everyone, bool Anonymous)> roles, Dictionary<Guid, Guid> securityRoles)
    {
        var generated = securityRoles.Values.ToHashSet();
        var everyone = roles.Where(role => role.Value is { Active: true, Everyone: true }).Select(role => securityRoles[role.Key]).ToArray();
        foreach (var mapping in _d.Store.All(Mappings).ToList())
        {
            if (mapping.LookupId("contact") is not { } contact || mapping.LookupId("systemuser") is not { } user) continue;
            if (mapping.LookupId("siteid") is { } site ? site != WebsiteId : !MapsWithoutSite) continue;
            // The mapping repeats the account of the contact, and the filters of the Account scope join it there.
            var account = _d.Store.Find("contact", contact)?["parentcustomerid"] as Reference? is { Table: "account" } parent ? parent.Id : (Guid?)null;
            if (mapping.LookupId("parentcustomerid") != account) _d.Update(Mappings, mapping.Id, new { parentcustomerid = account });
            UpdateMembership(contact, user, everyone, generated, roles, securityRoles);
        }
    }

    private void UpdateMembership(Guid contact, Guid user, Guid[] everyone, HashSet<Guid> generated,
        Dictionary<Guid, (bool Active, bool Everyone, bool Anonymous)> roles, Dictionary<Guid, Guid> securityRoles)
    {
        var wanted = new HashSet<Guid>(everyone);
        foreach (var link in _d.Store.Where(_d.Tables[LinkName], "contactid", contact))
            if (link["powerpagecomponentid"] is Guid role && roles.TryGetValue(role, out var facts) && facts is { Active: true, Anonymous: false }) wanted.Add(securityRoles[role]);
        var held = _d.Store.Where(_d.Tables["systemuserroles"], "systemuserid", user).Select(row => (Guid)row["roleid"]!).Where(generated.Contains).ToHashSet();
        foreach (var role in wanted)
            if (!held.Remove(role)) _d.Link("systemuserroles_association", user, role);
        foreach (var role in held) _d.Unlink("systemuserroles_association", user, role);
    }

    // Read on every parent: what a portal generates below a parent without it has not been seen, so this gives nothing.
    private static bool ParentsReadable(List<Rule> chain)
    {
        for (var i = 1; i < chain.Count; i++)
            if (!chain[i].Rights.HasFlag(Rights.Read)) return false;
        return true;
    }

    // Each role and privilege gets the same XML for a leaf. Keep it only for this generation and
    // leave a custom query untouched until one of its root roles actually uses it.
    private sealed class GeneratedFilter(List<Rule> chain)
    {
        private bool _ready;
        private string? _branch;

        public string? For(PowerPagesSite site, Guid webRole)
        {
            if (!chain[^1].Roles.Contains(webRole)) return null;
            if (!_ready)
            {
                _branch = site.Branch(chain, 0, "any");
                _ready = true;
            }
            return _branch;
        }
    }

    /// <summary>The part of a filter for one permission: empty for every row, null when it gives none.</summary>
    private string? Branch(List<Rule> chain, int level, string linkType)
    {
        var permission = chain[level];
        if (permission.Table is not { } name || !_d.Tables.TryGetValue(name, out var table)) return null;
        switch ((Scope)permission.Scope)
        {
            case Scope.Global:
                return "";
            case Scope.Self:
                return name == "contact" ? Own("contact", "contactid", linkType) : null;
            case Scope.Contact:
                return Join(table, permission.Relationship, "contact", linkType, Own("contact", "contactid", "inner"));
            case Scope.Account:
                return Join(table, permission.Relationship, "account", linkType, Own("parentcustomerid", "accountid", "inner"));
            case Scope.Parent:
                return Branch(chain, level + 1, "inner") is { } parent ? Join(table, permission.Relationship, chain[level + 1].Table!, linkType, parent) : null;
            case Scope.Custom:
                if (permission.Query is not { } query) return null;
                var parts = XDocument.Parse(query).Root!.Element("entity")!.Elements().Where(element => element.Name.LocalName is "filter" or "link-entity")
                    .Select(element => element.ToString(SaveOptions.DisableFormatting)).ToList();
                return parts.Count switch { 0 => null, 1 => parts[0], _ => $"""<filter type="and">{string.Concat(parts)}</filter>""" };
            default:
                return null;
        }
    }

    private static string Own(string from, string to, string linkType) =>
        $"""<link-entity name="{Mappings}" from="{from}" to="{to}" link-type="{linkType}"><filter><condition attribute="systemuser" operator="eq-userid" /></filter></link-entity>""";

    private static string Link(string name, string from, string to, string linkType, string body, string more = "") =>
        $"""<link-entity name="{name}" from="{from}" to="{to}" link-type="{linkType}"{more}>{body}</link-entity>""";

    private string? Join(TableModel table, string? relationship, string other, string linkType, string body)
    {
        if (!_d.Tables.TryGetValue(other, out var far)) return null;
        if (_d.OneToManyList.Find(r => r.SchemaName == relationship) is { } link)
        {
            if (link.Referencing == table.Name && link.Referenced == other) return Link(other, far.Id, SecurityElement.Escape(link.Column), linkType, body);
            return link.Referenced == table.Name && link.Referencing == other ? Link(other, link.Column, table.Id, linkType, body) : null;
        }

        if (_d.ManyToManyList.Find(r => r.SchemaName == relationship) is not { } many || many.First == many.Second) return null;
        if (!new[] { many.First, many.Second }.Order().SequenceEqual(new[] { table.Name, other }.Order())) return null;
        var (own, across) = many.First == table.Name ? (many.FirstColumn, many.SecondColumn) : (many.SecondColumn, many.FirstColumn);
        return Link(many.Intersect, own, table.Id, linkType, Link(other, far.Id, across, "inner", body), """ visible="false" intersect="true" """.TrimEnd());
    }
}

/// <summary>A privilege of a generated security role.</summary>
internal sealed record PortalPrivilege(string Name, string Depth, Guid? RecordFilter);
