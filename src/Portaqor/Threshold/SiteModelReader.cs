using System.Collections.Frozen;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Reads web roles, table permissions and the permission model of a site with one request, in either data model. Whatever has an
/// unknown shape is ignored and reported to staff.
/// </summary>
internal sealed class SiteModelReader(IApplicationConnection dataverse, ITableCatalog catalog, Registrations registrations, Notices notices)
{
    private const int WebRoleType = 11, TablePermissionType = 18;

    private static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    private static readonly (string Name, Privilege Privilege)[] Rights =
    [
        ("read", Privilege.Read), ("create", Privilege.Create), ("write", Privilege.Write), ("delete", Privilege.Delete), ("append", Privilege.Append), ("appendto", Privilege.AppendTo),
    ];

    public async Task<SiteModel> ReadAsync(SiteRuntime site, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var websites = await catalog.FindAsync(site.Environment, "powerpagesite", cancellationToken);
        var classicWebsites = await catalog.FindAsync(site.Environment, "adx_website", cancellationToken);
        var hasState = websites?.Columns.ContainsKey("enhancedauthorization") == true;
        var enhanced = websites is null ? [] : EnhancedQueries(site, hasState);
        var classic = classicWebsites is null ? [] : ClassicQueries(site);
        if (enhanced.Count + classic.Count == 0) throw Missing(site);

        // Query compilation needs the table of each query. Fetch the missing definitions together.
        FetchQuery[] queries = [.. enhanced, .. classic];
        await catalog.WarmAsync(site.Environment, queries.Select(query => query.Root.Name), cancellationToken);
        var answers = await dataverse.QueryManyAsync(site.Environment, queries, purpose, cancellationToken);
        SiteModel model;
        if (enhanced.Count > 0 && answers[0].Count == 1)
        {
            var state = hasState ? Value(answers[0][0], "enhancedauthorization") : null;
            var (roles, permissions) = FromComponents(answers[1]);
            model = new SiteModel(site, SiteStorage.Enhanced, Compare(site, state), roles, permissions, hasState && answers[2] is [{ } only] && only.Id == site.WebsiteId);
        }
        else if (classic.Count > 0 && answers[enhanced.Count].Count == 1)
        {
            var links = answers[enhanced.Count + 3].ToLookup(link => link.Get<Guid>("adx_entitypermissionid"), link => link.Get<Guid>("adx_webroleid"));
            model = new SiteModel(
                site,
                SiteStorage.Standard,
                // Such a site has no state, and enhanced authorization needs the other data model.
                Compare(site, null),
                [.. answers[enhanced.Count + 1].Select(ClassicRole)],
                [.. answers[enhanced.Count + 2].Select(row => ClassicPermission(row, links[row.Id]))],
                isOnlyEnhancedSite: false);
        }
        else
        {
            throw Missing(site);
        }

        // A portal has many permissions that this service never asks. They stay visible, but nobody has to act on them here.
        var used = UsedTables(site, model);
        var problems = Problems(model).ToLookup(problem => problem.Tables?.Any(used.Contains) != false, problem => problem.Text);
        notices.Set($"permissions/{site.Name}", [.. problems[true]], site.Environment, site, [.. problems[false]]);
        return model;
    }

    /// <summary>Tables that a registration of this site names, with those of the permissions above them. A rule of the application can ask the permissions as well, so each counts.</summary>
    private HashSet<string> UsedTables(SiteRuntime site, SiteModel model)
    {
        var tables = RuleOnRows.In(registrations, site.Environment).Where(rule => rule.Sites.Contains(site))
            .SelectMany(rule => rule.Data.Under is { } under ? [rule.Table, under.Table] : new[] { rule.Table }).ToHashSet(StringComparer.Ordinal);
        // Without its table the permission could be the one that is missing.
        tables.Add("");
        var above = new Queue<TablePermission>(model.Permissions.Values.Where(permission => tables.Contains(permission.Table)));
        var seen = new HashSet<Guid>();
        while (above.TryDequeue(out var permission))
        {
            if (!seen.Add(permission.Id) || permission.Parent is not { } id || !model.Permissions.TryGetValue(id, out var parent)) continue;
            tables.Add(parent.Table);
            above.Enqueue(parent);
        }

        return tables;
    }

    /// <summary>What staff should repair on the portal, each with the tables it is about. Null: it concerns the whole site.</summary>
    internal static List<(string[]? Tables, string Text)> Problems(SiteModel model)
    {
        var problems = new List<(string[]? Tables, string Text)>();
        if (model.Refusal is { } refusal) problems.Add((null, refusal));
        foreach (var role in model.Roles.Values.Where(role => role.IsActive && role.IsUnreadable).OrderBy(role => role.Id))
            problems.Add((null, $"The web role '{role.Name}' ({role.Id}) is ignored because its content cannot be read."));
        foreach (var name in model.RepeatedNames.Order(StringComparer.Ordinal)) problems.Add((null, $"Several active web roles are called '{name}'. A rule that names this role refuses everybody."));
        foreach (var permission in model.Permissions.Values.Where(permission => permission.IsActive).OrderBy(permission => permission.Id))
        {
            PermissionProblems(model, permission, problems);
        }

        if (model.Site.Model is PermissionModel.Enhanced)
        {
            foreach (var role in model.Roles.Values.Where(role => role is { IsActive: true, IsForAnonymous: false, SecurityRole: null } && model.Permissions.Values.Any(permission => permission.IsActive && permission.Roles.Contains(role.Id))).OrderBy(role => role.Id))
                problems.Add(([.. model.Permissions.Values.Where(permission => permission.IsActive && permission.Roles.Contains(role.Id)).Select(permission => permission.Table)], $"The web role '{role.Name}' ({role.Id}) names no security role of Power Pages, so its table permissions give nothing."));
        }

        foreach (var (table, name) in model.TooWideTables.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            problems.Add(([table], $"The baseline is refused for '{table}': the query of the Custom permission '{name}' joins other tables, and hosted portals leave the joins out."));
        return problems;
    }

    private static void PermissionProblems(SiteModel model, TablePermission permission, List<(string[]? Tables, string Text)> problems)
    {
        var label = $"The table permission '{permission.Name}' ({permission.Id})";
        if (permission.Fault is { } fault)
        {
            problems.Add(([permission.Table], $"{label} is ignored: {fault}"));
            return;
        }

        if (permission.Scope is PermissionScope.Custom && model.Site.Model is PermissionModel.Standard) problems.Add(([permission.Table], $"{label} is ignored: Custom access works only with enhanced authorization."));
        if (permission.Scope is PermissionScope.Global) GlobalProblems(model, permission, label, problems);
        var (root, broken) = InspectChain(model, permission);
        if (broken is not null) problems.Add(([permission.Table], $"{label} grants nothing: {broken}"));
        else if (ChildRoleWarning(model, permission, root) is { } warning) problems.Add(([permission.Table], warning));
    }

    /// <summary>The same advisory for the command as for the refreshable staff notice. No role names, IDs or free text from the portal.</summary>
    internal static IEnumerable<string> ChildRoleWarnings(SiteModel model)
    {
        foreach (var child in model.Permissions.Values.Where(permission => permission is { Counts: true, Scope: PermissionScope.Parent, Roles.Count: > 0 }).OrderBy(permission => permission.Id))
        {
            if (ChildRoleWarning(model, child, InspectChain(model, child).Root) is { } warning) yield return warning;
        }
    }

    private static string? ChildRoleWarning(SiteModel model, TablePermission child, TablePermission? root)
    {
        if (root is null || child.Scope is not PermissionScope.Parent || child.Roles.Count == 0 || child.Roles.SetEquals(root.Roles)) return null;
        var policy = model.Site.Settings.RequireChildPermissionRoles
            ? "RequireChildPermissionRoles also requires a matching role on each child that lists roles."
            : "The child inherits the root's web roles. Edit the roles on the root permission.";
        return $"The child permission on '{child.Table}' lists different web roles from the root permission on '{root.Table}'. {policy}";
    }

    private static void GlobalProblems(SiteModel model, TablePermission permission, string label, List<(string[]? Tables, string Text)> problems)
    {
        var roles = permission.Roles.Where(model.Roles.ContainsKey).Select(id => model.Roles[id]).Where(role => role is { IsActive: true } && (role.IsForAnonymous || role.IsForSignedIn));
        if (permission.Privileges is not Privilege.None)
        {
            foreach (var role in roles)
                problems.Add(([permission.Table], $"{label} opens every row of '{permission.Table}' to {Audience(role)} ({permission.Privileges})."));
        }

        // Without Read, the notice above does not tell that the rows below every row are open.
        if (!permission.Privileges.HasFlag(Privilege.Read)
            && model.Permissions.Values.Any(child => child.Counts && child.Scope is PermissionScope.Parent && child.Parent == permission.Id))
        {
            foreach (var role in roles)
                problems.Add(([permission.Table], $"{label} gives no Read on '{permission.Table}', and its child permissions still reach the rows below every one of its rows, for {Audience(role)}."));
        }
    }

    private static string Audience(WebRole role) => role.IsForSignedIn ? "everybody who is signed in" : "visitors who are not signed in";

    /// <summary>What is wrong with the chain of a permission, whoever asks. Null when nothing is.</summary>
    internal static string? Chain(SiteModel model, TablePermission leaf) => InspectChain(model, leaf).Fault;

    private static (TablePermission? Root, string? Fault) InspectChain(SiteModel model, TablePermission leaf)
    {
        var seen = new HashSet<Guid>();
        var current = leaf;
        while (true)
        {
            if (!seen.Add(current.Id)) return (null, "its parents form a circle.");
            if (seen.Count > BaselineCompiler.MostLevels) return (null, $"it has more than {BaselineCompiler.MostLevels} levels.");
            if (current.Scope is not PermissionScope.Parent) break;
            if (current.Parent is not { } id || !model.Permissions.TryGetValue(id, out var parent)) return (null, $"the parent of '{current.Name}' does not exist on this site.");
            if (!parent.IsActive) return (null, $"its parent '{parent.Name}' is inactive.");
            if (parent.Fault is not null) return (null, $"its parent '{parent.Name}' is ignored.");
            current = parent;
        }

        return current.Roles.Count == 0 ? (null, $"'{current.Name}' has no web role.") : (current, null);
    }

    private static string? Compare(SiteRuntime site, int? state) => (state, site.Model) switch
    {
        (null or 0, PermissionModel.Standard) or (3, PermissionModel.Enhanced) => null,
        (null or 0, _) => "The baseline is refused: PermissionModel is Enhanced, but enhanced authorization is off on this portal.",
        (3, _) => "The baseline is refused: PermissionModel is Standard, but this portal uses enhanced authorization.",
        (1, _) => "The baseline is refused: this portal is being switched to enhanced authorization.",
        (2, _) => "The baseline is refused: the switch of this portal to enhanced authorization has failed.",
        _ => $"The baseline is refused: this portal has the unknown permission model {state}.",
    };

    private static PortaqorException Missing(SiteRuntime site) =>
        new(ErrorCode.Failed, $"The website {site.WebsiteId} of the site '{site.Name}' does not exist in '{site.Environment.Name}'. Check WebsiteId.");

    // ------------------------------------------------------------------------------------------------ enhanced data model

    private static List<FetchQuery> EnhancedQueries(SiteRuntime site, bool hasState)
    {
        var website = FetchQuery.From("powerpagesite").Where("powerpagesiteid", Comparison.Equal, site.WebsiteId);
        var components = FetchQuery.From("powerpagecomponent").Select("name", "powerpagecomponenttype", "statecode", "content")
            .Where("powerpagesiteid", Comparison.Equal, site.WebsiteId)
            .Where("powerpagecomponenttype", Comparison.In, WebRoleType, TablePermissionType);
        return hasState
            ? [website.Select("powerpagesiteid", "enhancedauthorization"), components, FetchQuery.From("powerpagesite").Select("powerpagesiteid").Where("enhancedauthorization", Comparison.Equal, 3)]
            : [website.Select("powerpagesiteid"), components];
    }

    private static (List<WebRole> Roles, List<TablePermission> Permissions) FromComponents(IReadOnlyList<Row> rows)
    {
        var roles = new List<WebRole>();
        var permissions = new List<TablePermission>();
        foreach (var row in rows)
        {
            var name = row.Get<string>("name") ?? "";
            var active = Value(row, "statecode") is 0;
            var isRole = Value(row, "powerpagecomponenttype") is WebRoleType;
            try
            {
                using var document = JsonDocument.Parse(row.Get<string>("content") ?? "", Json);
                if (isRole)
                {
                    roles.Add(new WebRole(row.Id, name, active, Flag(document.RootElement, "authenticatedusersrole"), Flag(document.RootElement, "anonymoususersrole"))
                    {
                        SecurityRole = SecurityRole(document.RootElement),
                    });
                }
                else permissions.Add(Permission(row.Id, name, active, document.RootElement));
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            {
                // A role that cannot be read counts for nobody. It stays known, so that the names of roles are still compared.
                if (isRole) roles.Add(new WebRole(row.Id, name, active, false, false) { IsUnreadable = true });
                else permissions.Add(new TablePermission { Id = row.Id, Name = name, IsActive = active, Fault = $"its content has an unknown form ({exception.Message})." });
            }
        }

        return (roles, permissions);
    }

    private static Guid? SecurityRole(JsonElement content) =>
        content.TryGetProperty("securityrole", out var value) && value.ValueKind is JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) && id != Guid.Empty ? id : null;

    private static TablePermission Permission(Guid id, string name, bool active, JsonElement content)
    {
        var scope = content.GetProperty("scope").GetInt32();
        var table = content.GetProperty("entitylogicalname").GetString() ?? "";
        var query = content.TryGetProperty("permissionfetchxml", out var text) ? text.GetString() : null;
        var (compared, joins) = ReadQuery(query, table);
        return Judge(new TablePermission
        {
            Id = id,
            Name = name,
            IsActive = active,
            Table = table,
            Privileges = Rights.Aggregate(Privilege.None, (all, right) => Flag(content, right.Name) ? all | right.Privilege : all),
            Scope = (PermissionScope)scope,
            Relationship = RelationshipField(scope) is { } field && content.TryGetProperty(field, out var relationship) ? relationship.GetString() : null,
            Parent = content.TryGetProperty("parententitypermission", out var parent) && parent.GetString() is { Length: > 0 } parentId ? Guid.ParseExact(parentId, "D") : null,
            Roles = [.. content.GetProperty("adx_entitypermission_webrole").EnumerateArray().Select(role => Guid.ParseExact(role.GetString() ?? "", "D"))],
            Query = query,
            QueryColumns = compared,
            QueryJoins = joins,
        });
    }

    /// <summary>
    /// The columns of the table that a query of a Custom permission compares, which the portal applies also when the query joins other tables. Null
    /// when the query cannot be read.
    /// </summary>
    private static (FrozenSet<string>? Compared, bool Joins) ReadQuery(string? query, string table)
    {
        if (string.IsNullOrWhiteSpace(query)) return default;
        try
        {
            using var reader = XmlReader.Create(new StringReader(query), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var entities = XDocument.Load(reader).Descendants("entity").ToList();
            if (entities is not [var entity] || entity.Attribute("name")?.Value != table) return default;
            var compared = entity.Descendants("condition").Where(condition => !condition.Ancestors("link-entity").Any())
                .SelectMany(condition => new[] { condition.Attribute("attribute"), condition.Attribute("valueof") })
                .OfType<XAttribute>().Select(attribute => attribute.Value).ToFrozenSet(StringComparer.Ordinal);
            return (compared, entity.Descendants("link-entity").Any());
        }
        catch (XmlException)
        {
            return default;
        }
    }

    /// <summary>A missing right is not given. Anything else than true and false is an unknown form.</summary>
    private static bool Flag(JsonElement content, string name) =>
        content.TryGetProperty(name, out var value) && value.ValueKind is not JsonValueKind.Null && value.GetBoolean();

    // ------------------------------------------------------------------------------------------------ standard data model

    private static List<FetchQuery> ClassicQueries(SiteRuntime site) =>
    [
        FetchQuery.From("adx_website").Select("adx_websiteid").Where("adx_websiteid", Comparison.Equal, site.WebsiteId),
        FetchQuery.From("adx_webrole").Select("adx_name", "statecode", "adx_authenticatedusersrole", "adx_anonymoususersrole").Where("adx_websiteid", Comparison.Equal, site.WebsiteId),
        FetchQuery.From("adx_entitypermission")
            .Select("adx_entityname", "adx_entitylogicalname", "statecode", "adx_scope", "adx_contactrelationship", "adx_accountrelationship", "adx_parentrelationship", "adx_parententitypermission")
            .Select([.. Rights.Select(right => "adx_" + right.Name)])
            .Where("adx_websiteid", Comparison.Equal, site.WebsiteId),
        FetchQuery.Parse(
            $"""
            <fetch><entity name="adx_entitypermission_webrole"><attribute name="adx_entitypermissionid"/><attribute name="adx_webroleid"/>
              <link-entity name="adx_entitypermission" from="adx_entitypermissionid" to="adx_entitypermissionid" link-type="inner" alias="p">
                <filter><condition attribute="adx_websiteid" operator="eq" value="{site.WebsiteId}"/></filter>
              </link-entity></entity></fetch>
            """),
    ];

    private static WebRole ClassicRole(Row row) => new(
        row.Id, row.Get<string>("adx_name") ?? "", Value(row, "statecode") is 0, row.Get<bool?>("adx_authenticatedusersrole") is true, row.Get<bool?>("adx_anonymoususersrole") is true);

    private static TablePermission ClassicPermission(Row row, IEnumerable<Guid> roles)
    {
        var scope = Value(row, "adx_scope") ?? 0;
        return Judge(new TablePermission
        {
            Id = row.Id,
            Name = row.Get<string>("adx_entityname") ?? "",
            IsActive = Value(row, "statecode") is 0,
            Table = row.Get<string>("adx_entitylogicalname") ?? "",
            Privileges = Rights.Aggregate(Privilege.None, (all, right) => row.Get<bool?>("adx_" + right.Name) is true ? all | right.Privilege : all),
            Scope = (PermissionScope)scope,
            Relationship = RelationshipField(scope) is { } field ? row.Get<string>("adx_" + field) : null,
            // A lookup on hosted sites and the same ID as text in Mirage. Anything else is no parent, and then the permission is ignored.
            Parent = row.Get<object>("adx_parententitypermission") is string text ? Guid.TryParseExact(text, "D", out var parent) ? parent : null : row.Get<Guid?>("adx_parententitypermission"),
            Roles = [.. roles],
        });
    }

    // ------------------------------------------------------------------------------------------------ both

    private static string? RelationshipField(int scope) => (PermissionScope)scope switch
    {
        PermissionScope.Contact => "contactrelationship",
        PermissionScope.Account => "accountrelationship",
        PermissionScope.Parent => "parentrelationship",
        _ => null,
    };

    private static TablePermission Judge(TablePermission permission)
    {
        var fault = permission.Scope switch
        {
            var scope when !Enum.IsDefined(scope) => $"the scope {(int)scope} is unknown.",
            _ when !Names.IsColumn(permission.Table) => $"'{permission.Table}' is not the name of one table.",
            var scope when RelationshipField((int)scope) is not null && string.IsNullOrEmpty(permission.Relationship) => $"{scope} access needs a relationship.",
            PermissionScope.Parent when permission.Parent is null => "Parent access needs a parent permission.",
            PermissionScope.Self when permission.Table != "contact" => "Self access is only for the table contact.",
            _ => null,
        };
        return fault is null ? permission : permission with { Fault = fault };
    }

    private static int? Value(Row row, string column) => row.Get<int?>(column);
}
