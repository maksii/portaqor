using System.Text.Json;
using System.Text.Json.Nodes;

namespace Portaqor.Testing;

/// <summary>The two ways Power Pages stores a site in Dataverse.</summary>
public enum DataModel
{
    /// <summary>Tables that start with <c>adx_</c>.</summary>
    Standard,

    /// <summary><c>powerpagesite</c> and JSON in <c>powerpagecomponent</c>.</summary>
    Enhanced,
}

/// <summary>Scope of a table permission. The numbers are those of Power Pages.</summary>
public enum Scope
{
    /// <summary>Every row.</summary>
    Global = 756150000,

    /// <summary>Rows linked to the contact.</summary>
    Contact = 756150001,

    /// <summary>Rows linked to the contact's account.</summary>
    Account = 756150002,

    /// <summary>Rows linked to a row that the parent permission gives.</summary>
    Parent = 756150003,

    /// <summary>The contact's own row.</summary>
    Self = 756150004,

    /// <summary>Rows of a FetchXML query. It works only together with enhanced authorization.</summary>
    Custom = 756150005,
}

/// <summary>
/// One Power Pages site: its web roles, table permissions and people, stored as rows exactly as a real environment stores them. Everything can be
/// changed at any time. <see cref="Allows"/> computes who may do what independently of Portaqor, as an oracle for tests.
/// </summary>
public sealed partial class PowerPagesSite
{
    private const string RoleLink = "powerpagecomponent_mspp_webrole_contact";
    private const int SiteSetting = 9, WebRole = 11, TablePermission = 18;
    private readonly FakeDataverse _d;
    private SiteRules? _model;

    private sealed record SiteRules(long Version, List<Rule> Permissions, Dictionary<Guid, (bool Active, bool Everyone, bool Anonymous)> Roles)
    {
        public List<List<Rule>> Chains { get; } = ActiveChains(Permissions);
    }

    private sealed record Rule(Guid Id, bool Active, string? Table, Rights Rights, int Scope, string? Relationship, Guid? Parent, IReadOnlyList<Guid> Roles, string? Query);

    internal PowerPagesSite(FakeDataverse dataverse, string name, DataModel model, Guid websiteId, int? enhancedAuthorization)
    {
        _d = dataverse;
        Name = name;
        Model = model;
        WebsiteId = websiteId;
        if (model == DataModel.Standard)
        {
            AddStandardTables(_d);
            _d.Add("adx_website", websiteId, new { adx_name = name });
        }
        else
        {
            AddEnhancedTables(_d);
            _d.Add("powerpagesite", websiteId, new { name, datamodelversion = "2.0", enhancedauthorization = enhancedAuthorization, content = "{}" });
        }
        AuthenticatedUsers = Role("Authenticated Users", authenticated: true);
        AnonymousUsers = Role("Anonymous Users", anonymous: true);
    }

    /// <summary>Name of the site.</summary>
    public string Name { get; }

    /// <summary>How the site is stored.</summary>
    public DataModel Model { get; }

    /// <summary>ID of the website row.</summary>
    public Guid WebsiteId { get; }

    /// <summary>The role of everyone who is signed in. Contacts have no link to it.</summary>
    public Guid AuthenticatedUsers { get; }

    /// <summary>The role of visitors who are not signed in.</summary>
    public Guid AnonymousUsers { get; }

    /// <summary>True lets mapping rows without a site belong to this site, as Mirage writes them.</summary>
    internal bool MapsWithoutSite { get; set; }

    /// <summary>Changes the state of enhanced authorization: null, 0 off, 1 migrating, 2 failed, 3 on.</summary>
    internal void SetEnhancedAuthorization(int? state) => _d.Update("powerpagesite", WebsiteId, new { enhancedauthorization = state });

    // ------------------------------------------------------------------------------------------------ roles

    /// <summary>Adds a web role and returns its ID.</summary>
    public Guid Role(string name, Guid? id = null, bool active = true, bool authenticated = false, bool anonymous = false)
    {
        var state = new { statecode = active ? 0 : 1, statuscode = active ? 1 : 2 };
        var key = id ?? Guid.CreateVersion7();
        if (Model == DataModel.Standard)
        {
            return _d.Add("adx_webrole", key, new
            {
                adx_name = name, adx_websiteid = WebsiteId, adx_authenticatedusersrole = authenticated, adx_anonymoususersrole = anonymous, state.statecode, state.statuscode,
            });
        }

        var security = SecurityRoleOf(key);
        _d.Add("role", security, new { name = $"{name} of {Name} ({key:N})", businessunitid = _d.BusinessUnitId, parentrootroleid = security });
        return _d.Add("powerpagecomponent", key, new
        {
            name, powerpagecomponenttype = WebRole, powerpagesiteid = WebsiteId, state.statecode, state.statuscode,
            content = new JsonObject { ["authenticatedusersrole"] = authenticated, ["anonymoususersrole"] = anonymous, ["securityrole"] = security.ToString("D") }.ToJsonString(),
        });
    }

    /// <summary>Web roles by name.</summary>
    internal IReadOnlyDictionary<string, Guid> Roles()
    {
        lock (_d.Store.Gate) return RoleRows().GroupBy(row => row.Name, StringComparer.Ordinal).ToDictionary(rows => rows.Key, rows => rows.First().Id, StringComparer.Ordinal);
    }

    /// <summary>Look up one role while creating a contact under the store lock.</summary>
    internal Guid? RoleId(string name)
    {
        foreach (var row in RoleRows())
            if (row.Name == name) return row.Id;
        return null;
    }

    private IEnumerable<(string Name, Guid Id)> RoleRows()
    {
        var (table, name, site) = Model == DataModel.Standard ? ("adx_webrole", "adx_name", "adx_websiteid") : ("powerpagecomponent", "name", "powerpagesiteid");
        foreach (var row in _d.Store.Where(_d.Tables[table], site, WebsiteId))
            if (Model == DataModel.Standard || row["powerpagecomponenttype"] is WebRole) yield return ((string)row[name]!, row.Id);
    }

    /// <summary>Switches a web role or a table permission on or off.</summary>
    public void SetActive(Guid roleOrPermission, bool active)
    {
        var table = Model == DataModel.Enhanced ? "powerpagecomponent" : _d.Find("adx_webrole", roleOrPermission) is null ? "adx_entitypermission" : "adx_webrole";
        _d.Update(table, roleOrPermission, new { statecode = active ? 0 : 1, statuscode = active ? 1 : 2 });
    }

    /// <summary>Gives a contact a web role.</summary>
    public PowerPagesSite Assign(Guid contact, params Guid[] roles)
    {
        foreach (var role in roles) _d.Link(LinkName, role, contact);
        return this;
    }

    /// <summary>Takes a web role from a contact.</summary>
    public PowerPagesSite Unassign(Guid contact, params Guid[] roles)
    {
        foreach (var role in roles) _d.Unlink(LinkName, role, contact);
        return this;
    }

    /// <summary>Adds a site setting and returns its ID. Sites without one use the default of the portal.</summary>
    /// <param name="name">Such as <c>KnowledgeManagement/NotesFilter</c>.</param>
    /// <param name="value">Its value.</param>
    /// <param name="active">An inactive one stays in the list of settings.</param>
    /// <param name="fromVariable">The value comes from an environment variable instead.</param>
    public Guid Setting(string name, string? value, bool active = true, bool fromVariable = false)
    {
        var (statecode, statuscode, source) = (active ? 0 : 1, active ? 1 : 2, fromVariable ? 1 : 0);
        return Model == DataModel.Standard
            ? _d.Add("adx_sitesetting", new { adx_name = name, adx_value = value, adx_source = source, adx_websiteid = WebsiteId, statecode, statuscode })
            : _d.Add("powerpagecomponent", new
            {
                name, powerpagecomponenttype = SiteSetting, powerpagesiteid = WebsiteId, statecode, statuscode,
                content = new JsonObject { ["value"] = value, ["source"] = source }.ToJsonString(),
            });
    }

    private string LinkName => Model == DataModel.Standard ? "adx_webrole_contact" : RoleLink;

    // ------------------------------------------------------------------------------------------------ permissions

    /// <summary>Adds a table permission and returns its ID.</summary>
    /// <param name="name">Name of the permission.</param>
    /// <param name="table">Logical name of the table.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="rights">What it allows.</param>
    /// <param name="roles">Web roles that have it.</param>
    /// <param name="relationship">Schema name of the relationship, for Contact, Account and Parent.</param>
    /// <param name="parent">Parent permission, for Parent.</param>
    /// <param name="active">False for an inactive permission.</param>
    /// <param name="id">ID of the row.</param>
    /// <param name="fetchXml">The query, for Custom.</param>
    public Guid Permission(string name, string? table, Scope scope, Rights rights, IEnumerable<Guid> roles, string? relationship = null, Guid? parent = null,
        bool active = true, Guid? id = null, string? fetchXml = null)
    {
        var key = id ?? Guid.CreateVersion7();
        var assigned = roles.ToList();
        var state = new { statecode = active ? 0 : 1, statuscode = active ? 1 : 2 };
        if (Model == DataModel.Standard)
        {
            var values = new Dictionary<string, object?>
            {
                ["adx_entityname"] = name, ["adx_entitylogicalname"] = table, ["adx_scope"] = (int)scope, ["adx_websiteid"] = WebsiteId,
                ["adx_parententitypermission"] = parent, ["statecode"] = state.statecode, ["statuscode"] = state.statuscode,
            };
            if (relationship is not null) values[$"adx_{RelationshipField(scope)}"] = relationship;
            foreach (var (right, field) in StandardRightFields) values[field] = rights.HasFlag(right);
            _d.Add("adx_entitypermission", key, values);
            foreach (var role in assigned) _d.Link("adx_entitypermission_webrole", key, role);
            return key;
        }
        var content = new JsonObject { ["entityname"] = name, ["entitylogicalname"] = table, ["scope"] = (int)scope };
        foreach (var (right, field) in RightFields) content[field] = rights.HasFlag(right);
        if (relationship is not null) content[RelationshipField(scope)] = relationship;
        if (parent is not null) content["parententitypermission"] = parent.Value.ToString("D");
        if (fetchXml is not null) content["permissionfetchxml"] = fetchXml;
        content["adx_entitypermission_webrole"] = new JsonArray([.. assigned.Select(role => (JsonNode)role.ToString("D"))]);
        return AddPermission(key, name, content, state.statecode);
    }

    /// <summary>Adds a permission of an enhanced site with exactly this content, for shapes that Portaqor must refuse.</summary>
    internal Guid PermissionWithContent(string name, string content)
    {
        if (Model != DataModel.Enhanced) throw new InvalidOperationException("Only the enhanced data model stores content.");
        return _d.Add("powerpagecomponent", new { name, powerpagecomponenttype = TablePermission, powerpagesiteid = WebsiteId, content });
    }

    /// <summary>Changes what a permission allows.</summary>
    public void SetRights(Guid permission, Rights rights)
    {
        if (Model == DataModel.Standard)
        {
            _d.Update("adx_entitypermission", permission, StandardRightFields.ToDictionary(f => f.Field, f => (object?)rights.HasFlag(f.Right)));
            return;
        }
        var content = JsonNode.Parse((string)_d.Find("powerpagecomponent", permission)!["content"]!)!.AsObject();
        foreach (var (right, field) in RightFields) content[field] = rights.HasFlag(right);
        _d.Update("powerpagecomponent", permission, new { content = content.ToJsonString() });
    }

    // Real sites hold both compact and indented JSON, so every second permission is written with spaces.
    private Guid AddPermission(Guid id, string name, JsonObject content, int state) => _d.Add("powerpagecomponent", id, new
    {
        name, powerpagecomponenttype = TablePermission, powerpagesiteid = WebsiteId, statecode = state, statuscode = state + 1,
        content = content.ToJsonString(new JsonSerializerOptions { WriteIndented = _d.Store.Version % 2 == 0 }),
    });

    private static readonly (Rights Right, string Field)[] RightFields =
    [
        (Rights.Read, "read"), (Rights.Create, "create"), (Rights.Write, "write"), (Rights.Delete, "delete"), (Rights.Append, "append"), (Rights.AppendTo, "appendto"),
    ];

    private static readonly (Rights Right, string Field)[] StandardRightFields = [.. RightFields.Select(f => (f.Right, "adx_" + f.Field))];

    private static string RelationshipField(Scope scope) => $"{scope.ToString().ToLowerInvariant()}relationship";

    // ------------------------------------------------------------------------------------------------ mapped users

    /// <summary>Adds the Dataverse user that an enhanced site keeps for a contact, with its mapping row. It gets the generated security roles of the
    /// contact's web roles, see <see cref="Lagging"/>. An application acts as it only with both privileges of
    /// <see cref="SecurityRole.GrantActForContacts"/>.</summary>
    /// <param name="contact">The contact.</param>
    /// <param name="withSite">False leaves the site of the mapping empty.</param>
    /// <param name="userType">Column <c>systemmanagedusertype</c>; 1 is right.</param>
    /// <param name="disabled">True for a disabled user.</param>
    /// <param name="active">False for an inactive mapping row.</param>
    /// <returns>ID of the user.</returns>
    public Guid MapUser(Guid contact, bool withSite = true, int userType = 1, bool disabled = false, bool active = true)
    {
        var user = _d.Add("systemuser", new
        {
            fullname = _d.Find("contact", contact)?["fullname"], isdisabled = disabled, systemmanagedusertype = userType, accessmode = 4,
        });
        AddMapping(contact, user, withSite, active);
        return user;
    }

    /// <summary>Adds only a mapping row, for wrong and incomplete mappings.</summary>
    internal Guid AddMapping(Guid? contact, Guid? user, bool withSite = true, bool active = true) => _d.Add("powerpagesusermapping", new
    {
        contact, systemuser = user, siteid = withSite ? WebsiteId : (Guid?)null,
        statecode = active ? 0 : 1, statuscode = active ? 1 : 2,
    });

    // ------------------------------------------------------------------------------------------------ the oracle

    /// <summary>
    /// Whether the portal lets a contact act on an existing row. Every level of the chain and the contact must be active.
    /// The leaf supplies the rights. The root supplies the roles for the entire chain, even if a child lists other roles.
    /// A root without roles grants nothing.
    /// </summary>
    internal bool Allows(Guid contact, Rights right, string table, Guid id)
    {
        lock (_d.Store.Gate)
            return _d.Store.Find("contact", contact) is { } person && person["statecode"] is 0
                && _d.Store.Find(table, id) is { } row && Chains(contact, right, row.Table.Name).Any(chain => Reaches(chain, 0, row, contact));
    }

    /// <summary>IDs of all rows of a table for which <see cref="Allows"/> is true.</summary>
    internal IReadOnlySet<Guid> Allowed(Guid contact, Rights right, string table)
    {
        lock (_d.Store.Gate)
        {
            var rows = _d.Store.All(table);
            if (rows.Count == 0 || _d.Store.Find("contact", contact)?["statecode"] is not 0) return new HashSet<Guid>();
            var chains = Chains(contact, right, table).ToList();
            if (chains.Count == 0) return new HashSet<Guid>();
            if (chains[0][0].Scope == (int)Scope.Global) return rows.Select(row => row.Id).ToHashSet();

            // Compile custom filters on first use, in grant order, and never keep them across scans.
            var queries = new Dictionary<Guid, FetchXml>();
            var result = new HashSet<Guid>();
            foreach (var row in rows)
                foreach (var chain in chains)
                    if (Reaches(chain, 0, row, contact, queries))
                    {
                        result.Add(row.Id);
                        break;
                    }
            return result;
        }
    }

    /// <summary>Whether a permission with Global access gives the contact the right on the table, by the rules of <see cref="Allows"/>.</summary>
    internal bool HoldsGlobal(Guid contact, Rights right, string table)
    {
        lock (_d.Store.Gate)
            return _d.Store.Find("contact", contact)?["statecode"] is 0 && Chains(contact, right, table).Any(chain => chain[0].Scope == (int)Scope.Global);
    }

    /// <summary>Every usable chain, from the permission on the table up to its root.</summary>
    private IEnumerable<List<Rule>> Chains(Guid contact, Rights right, string table)
    {
        var model = Load();
        var roles = model.Roles;
        var mine = roles.Where(r => r.Value is { Active: true, Everyone: true }).Select(r => r.Key).ToHashSet();
        var (first, second) = Model == DataModel.Standard ? ("adx_webroleid", "contactid") : ("powerpagecomponentid", "contactid");
        foreach (var link in _d.Store.Where(_d.Tables[LinkName], second, contact))
            if (link[first] is Guid role && roles.TryGetValue(role, out var facts) && facts is { Active: true, Anonymous: false }) mine.Add(role);

        return MatchingChains(model.Chains, mine, table, right);
    }

    private static IEnumerable<List<Rule>> MatchingChains(List<List<Rule>> chains, HashSet<Guid> mine, string table, Rights right)
    {
        Dictionary<Guid, bool>? inherited = null;
        foreach (var chain in chains)
        {
            if (chain[0].Table != table || !chain[0].Rights.HasFlag(right)) continue;
            var root = chain[^1];
            if (chain.Count == 1)
            {
                if (mine.Overlaps(root.Roles)) yield return chain;
                continue;
            }
            // Siblings share one decision for this contact, including when no role matched.
            inherited ??= [];
            if (!inherited.TryGetValue(root.Id, out var granted)) inherited[root.Id] = granted = mine.Overlaps(root.Roles);
            if (granted) yield return chain;
        }
    }

    // The paths depend only on this version of the site. Check the contact's roles on every request.
    private static List<List<Rule>> ActiveChains(List<Rule> permissions)
    {
        Dictionary<Guid, Rule>? byId = null;
        var result = new List<List<Rule>>(permissions.Count);
        foreach (var leaf in permissions)
        {
            if (!leaf.Active || leaf.Table is null) continue;
            var chain = new List<Rule>();
            Rule? current = leaf;
            while (current is { Active: true } && chain.Count < 16 && !chain.Contains(current))
            {
                chain.Add(current);
                if (current.Scope != (int)Scope.Parent)
                {
                    result.Add(chain);
                    break;
                }
                if (current.Parent is not { } parent) break;
                byId ??= permissions.ToDictionary(rule => rule.Id);
                current = byId.GetValueOrDefault(parent);
            }
        }
        return result;
    }

    private bool Reaches(List<Rule> chain, int level, DataverseRow row, Guid contact, Dictionary<Guid, FetchXml>? queries = null)
    {
        var permission = chain[level];
        switch ((Scope)permission.Scope)
        {
            case Scope.Global:
                return true;
            case Scope.Self:
                return row.Table.Name == "contact" && row.Id == contact;
            case Scope.Contact:
                return Related(row, permission.Relationship, "contact").Any(r => r.Id == contact);
            case Scope.Account:
                return _d.Store.Find("contact", contact)?["parentcustomerid"] is Reference { Table: "account" } account
                    && Related(row, permission.Relationship, "account").Any(r => r.Id == account.Id);
            case Scope.Parent:
                return Related(row, permission.Relationship, chain[level + 1].Table!).Any(r => Reaches(chain, level + 1, r, contact, queries));
            case Scope.Custom:
                // Only Dataverse itself evaluates such a query, so it needs enhanced authorization.
                if (queries?.TryGetValue(permission.Id, out var known) == true) return known.Matches(row);
                if (permission.Query is not { } query || _d.Store.Find("powerpagesite", WebsiteId)?["enhancedauthorization"] is not 3) return false;
                var filter = new FetchXml(_d, new Principal(_d, _d.SystemUserId, null), row.Table, query);
                if (queries is not null) queries[permission.Id] = filter;
                return filter.Matches(row);
            default:
                return false;
        }
    }

    private IEnumerable<DataverseRow> Related(DataverseRow row, string? relationship, string other)
    {
        if (_d.OneToManyList.Find(r => r.SchemaName == relationship) is { } link)
        {
            if (link.Referencing == row.Table.Name && link.Referenced == other)
                return row[link.Column] is Reference target && target.Table == other && _d.Store.Find(other, target.Id) is { } found ? [found] : [];
            return link.Referenced == row.Table.Name && link.Referencing == other
                ? _d.Store.Where(_d.Tables[other], link.Column, row.Id).Where(r => r[link.Column] is Reference back && back.Table == row.Table.Name) : [];
        }
        return ManyRelated(row, relationship, other);
    }

    private IEnumerable<DataverseRow> ManyRelated(DataverseRow row, string? relationship, string other)
    {
        if (_d.ManyToManyList.Find(r => r.SchemaName == relationship) is not { } many || many.First == many.Second) return [];
        if (!(many.First == row.Table.Name && many.Second == other || many.Second == row.Table.Name && many.First == other)) return [];
        var (own, far) = many.First == row.Table.Name ? (many.FirstColumn, many.SecondColumn) : (many.SecondColumn, many.FirstColumn);
        return _d.Store.Where(_d.Tables[many.Intersect], own, row.Id).Select(r => _d.Store.Find(other, (Guid)r[far]!)).OfType<DataverseRow>();
    }

    private SiteRules Load()
    {
        if (_model is { } known && known.Version == _d.Store.Version) return known;
        var roles = new Dictionary<Guid, (bool, bool, bool)>();
        var permissions = new List<Rule>();
        if (Model == DataModel.Standard) LoadStandard(permissions, roles);
        else LoadEnhanced(permissions, roles);
        return _model = new SiteRules(_d.Store.Version, permissions, roles);
    }

    private void LoadStandard(List<Rule> permissions, Dictionary<Guid, (bool, bool, bool)> roles)
    {
        foreach (var row in _d.Store.Where(_d.Tables["adx_webrole"], "adx_websiteid", WebsiteId))
            roles[row.Id] = (row["statecode"] is 0, row["adx_authenticatedusersrole"] is true, row["adx_anonymoususersrole"] is true);
        foreach (var row in _d.Store.Where(_d.Tables["adx_entitypermission"], "adx_websiteid", WebsiteId))
        {
            var scope = row["adx_scope"] as int? ?? 0;
            var rights = Rights.None;
            foreach (var (right, field) in StandardRightFields)
                if (row[field] is true) rights |= right;
            permissions.Add(new Rule(row.Id, row["statecode"] is 0, row["adx_entitylogicalname"] as string, rights, scope,
                row[$"adx_{RelationshipField((Scope)scope)}"] as string, row.LookupId("adx_parententitypermission"),
                [.. _d.Store.Where(_d.Tables["adx_entitypermission_webrole"], "adx_entitypermissionid", row.Id).Select(r => (Guid)r["adx_webroleid"]!)], null));
        }
    }

    private void LoadEnhanced(List<Rule> permissions, Dictionary<Guid, (bool, bool, bool)> roles)
    {
        foreach (var row in _d.Store.Where(_d.Tables["powerpagecomponent"], "powerpagesiteid", WebsiteId))
        {
            if (row["powerpagecomponenttype"] is not (WebRole or TablePermission) || Parse(row["content"] as string) is not { } content) continue;
            if (row["powerpagecomponenttype"] is WebRole)
                roles[row.Id] = (row["statecode"] is 0, Flag(content["authenticatedusersrole"]), Flag(content["anonymoususersrole"]));
            else permissions.Add(EnhancedPermission(row, content));
        }

        static JsonObject? Parse(string? text)
        {
            try
            {
                return JsonNode.Parse(text ?? "") as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static Rule EnhancedPermission(DataverseRow row, JsonObject content)
    {
        var scope = content["scope"] is JsonValue number && number.TryGetValue<int>(out var value) ? value : 0;
        var rights = Rights.None;
        foreach (var (right, field) in RightFields)
            if (Flag(content[field])) rights |= right;
        return new Rule(row.Id, row["statecode"] is 0, Text(content["entitylogicalname"]), rights, scope,
            Text(content[RelationshipField((Scope)scope)]), Guid.TryParse(Text(content["parententitypermission"]), out var parent) ? parent : null,
            content["adx_entitypermission_webrole"] is JsonArray list ? [.. list.Select(r => Guid.TryParse(Text(r), out var id) ? id : Guid.Empty)] : [],
            Text(content["permissionfetchxml"]));

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool Flag(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    // ------------------------------------------------------------------------------------------------ tables

    private static void AddStandardTables(FakeDataverse d)
    {
        if (d.Tables.ContainsKey("adx_website")) return;
        d.Table("adx_website", t => t.Text("adx_primarydomainname"), name: "adx_name");
        d.Table("adx_webrole", t => t.Lookup("adx_websiteid", "adx_website", "adx_website_webrole").Boolean("adx_authenticatedusersrole")
            .Boolean("adx_anonymoususersrole").Memo("adx_description"), name: "adx_name", organizationOwned: true);
        d.Table("adx_entitypermission", t => t.Text("adx_entitylogicalname").Lookup("adx_websiteid", "adx_website", "adx_website_entitypermission")
            .Choice("adx_scope", [.. Enum.GetValues<Scope>().Select(s => ((int)s, s.ToString()))])
            .Boolean("adx_read").Boolean("adx_write").Boolean("adx_create").Boolean("adx_delete").Boolean("adx_append").Boolean("adx_appendto")
            .Text("adx_contactrelationship").Text("adx_accountrelationship").Text("adx_parentrelationship")
            .Lookup("adx_parententitypermission", "adx_entitypermission", "adx_entitypermission_entitypermission"), name: "adx_entityname", organizationOwned: true);
        d.Table("adx_sitesetting", t => t.Memo("adx_value").Memo("adx_description").Choice("adx_source", (0, "Table"), (1, "Environment Variable"))
            .Lookup("adx_websiteid", "adx_website", "adx_website_sitesetting"), name: "adx_name", organizationOwned: true);
        d.ManyToMany("adx_webrole_contact", "adx_webrole", "contact");
        d.ManyToMany("adx_entitypermission_webrole", "adx_entitypermission", "adx_webrole");
    }

    private static void AddEnhancedTables(FakeDataverse d)
    {
        if (d.Tables.ContainsKey("powerpagesite")) return;
        d.Table("powerpagesite", t => t.Memo("content", 1_048_576).Text("datamodelversion")
            .Choice("enhancedauthorization", (0, "Disabled"), (1, "Migration in progress"), (2, "Migration Failed"), (3, "Enabled"))
            .Text("primarydomainname", 200), name: "name");
        d.Table("powerpagesitelanguage", t => t.Text("displayname", 200).Text("languagecode", 10).Integer("lcid").Memo("content")
            .Lookup("powerpagesiteid", "powerpagesite", "powerpagesite_powerpagesitelanguage"), name: "name");
        d.Table("powerpagecomponent", t => t.Memo("content", 1_048_576)
            .Choice("powerpagecomponenttype", (1, "Publishing State"), (2, "Web Page"), (6, "Page Template"), (8, "Web Template"), (SiteSetting, "Site Setting"),
                (10, "Web Page Access Control Rule"), (WebRole, "Web Role"), (12, "Website Access"), (TablePermission, "Table Permission"),
                (28, "Column Permission Profile"), (29, "Column Permission"))
            .Lookup("powerpagesiteid", "powerpagesite", "powerpagesite_powerpagecomponent")
            .Lookup("powerpagesitelanguageid", "powerpagesitelanguage", "powerpagesitelanguage_powerpagecomponent"), name: "name");
        d.Table("recordfilter", t => t.Memo("fetchxml", 1_048_576).Text("uniquename"), name: "name", organizationOwned: true).PrivilegeName = "RecordFilter";
        d.Table("powerpagesusermapping", t => t.Lookup("contact", "contact", "powerpagesusermapping_Contact_contact", "Contact")
            .Lookup("systemuser", "systemuser", "powerpagesusermapping_SystemUser_systemuser", "SystemUser")
            .Lookup("parentcustomerid", "account", "powerpagesusermapping_customer_accounts", "ParentCustomerId")
            .Lookup("siteid", "powerpagesite", "powerpagesite_powerpagesusermapping", "siteid_powerpagesite"), name: "name");
        // The entity set really ends with "set", unlike the other tables.
        d.ManyToMany(RoleLink, "powerpagecomponent", "contact");
    }
}
