using System.Text.Json.Nodes;

namespace Portaqor.Testing;

/// <summary>The metadata part of the Web API: tables, columns, keys and relationships.</summary>
internal sealed class Metadata(FakeDataverse d)
{
    private const string Crm = "Microsoft.Dynamics.CRM.";
    private static readonly string[] Collections = ["Attributes", "Keys", "ManyToOneRelationships", "OneToManyRelationships", "ManyToManyRelationships"];

    /// <summary>Properties that only the types derived from AttributeMetadata have. They can be selected only after a cast.</summary>
    private static readonly HashSet<string> Derived = ["Targets", "MaxLength", "Precision", "Format", "DateTimeBehavior", "OptionSet"];

    private sealed class JsonTarget(JsonObject json) : IFilterTarget
    {
        public object? Value(string path)
        {
            JsonNode? node = json;
            foreach (var part in path.Split('/')) node = (node as JsonObject)?[part];
            return node is not JsonValue value ? null : value.TryGetValue<string>(out var text) ? text : value.TryGetValue<bool>(out var flag) ? flag : value.GetValue<int>();
        }

        public object? Convert(string path, string literal) => Value(path) switch
        {
            bool => literal == "true",
            int => int.Parse(literal, System.Globalization.CultureInfo.InvariantCulture),
            _ => literal,
        };

        public IEnumerable<IFilterTarget> Members(string path) => (json[path] as JsonArray ?? []).OfType<JsonObject>().Select(o => new JsonTarget(o));
    }

    /// <summary>
    /// As observed in Dataverse: reading table definitions needs a privilege for tables, columns and relationships each, and for the alternate
    /// keys the privilege of the system jobs that create their indexes.
    /// </summary>
    private static void Demand(ApiRequest request, List<string> segments)
    {
        var asked = string.Join('/', segments) + request.Query.GetValueOrDefault("$expand");
        foreach (var (part, privilege) in new[] { ("EntityDefinitions", "prvReadEntity"), ("Attributes", "prvReadAttribute"), ("Relationship", "prvReadRelationship"), ("Keys", "prvReadAsyncOperation") })
            if (asked.Contains(part, StringComparison.Ordinal) && !request.Principal.Has(privilege))
                throw DataverseError.MissingPrivilege(request.Principal, privilege, null);
    }

    public ApiResponse Get(ApiRequest request, List<string> segments)
    {
        Demand(request, segments);
        var result = Find(request, segments);
        var body = result.ToJsonString();
        var etag = $"\"{StableId.For(body):N}\"";
        var response = request.Headers.GetValueOrDefault("If-None-Match") == etag ? new ApiResponse(304) : new ApiResponse(200, body);
        response.Headers["ETag"] = etag;
        return response;
    }

    private JsonObject Find(ApiRequest request, List<string> segments)
    {
        var (root, key) = Engine.Segment(segments[0]);
        var tables = root == "EntityDefinitions";
        IEnumerable<JsonObject> items = tables ? d.Tables.Values.Select(Table) : d.OneToManyList.Select(Relationship).Concat(d.ManyToManyList.Select(Relationship));
        var type = tables ? "EntityMetadata" : "RelationshipMetadataBase";
        var one = key is null ? null : Keyed(items, type, key);
        var cast = false;
        for (var index = 1; index < segments.Count; index++)
        {
            var segment = segments[index];
            if (segment.StartsWith(Crm, StringComparison.Ordinal))
            {
                cast = true;
                items = Cast(items, one, segment);
                continue;
            }

            var (child, childKey) = Engine.Segment(segment);
            if (one is null || !Collections.Contains(child)) throw DataverseError.NoSegment(segment);
            items = ((JsonArray)one[child]!).OfType<JsonObject>();
            one = childKey is null ? null : Keyed(items, child, childKey);
            cast = false;
        }

        if (one is not null)
        {
            var shaped = Shape(one, request.Query, cast);
            shaped.Insert(0, "@odata.context", $"{d.Api}$metadata#{root}/$entity");
            return shaped;
        }
        return new JsonObject { ["@odata.context"] = $"{d.Api}$metadata#{root}", ["value"] = Shape(items, request.Query, cast) };
    }

    private static IEnumerable<JsonObject> Cast(IEnumerable<JsonObject> items, JsonObject? one, string segment)
    {
        var type = segment[Crm.Length..];
        if (one is null) return items.Where(item => Is(item, type));
        if (!Is(one, type)) throw DataverseError.NoSegment(segment);
        return [one];
    }

    private JsonObject Keyed(IEnumerable<JsonObject> items, string type, string key)
    {
        var byId = Guid.TryParse(key, out var id);
        var name = type == "RelationshipMetadataBase" || type.EndsWith("Relationships", StringComparison.Ordinal) ? "SchemaName" : "LogicalName";
        var value = byId ? id.ToString("D") : KeyValue(key, name);
        JsonObject? found;
        if (type == "EntityMetadata")
        {
            // A startup can ask three times for each of hundreds of tables. Only build the document it asked for.
            var table = byId ? d.Tables.Values.FirstOrDefault(candidate => candidate.MetadataId == id) : d.Tables.GetValueOrDefault(value);
            found = table is null ? null : Table(table);
        }
        else
        {
            var property = byId ? "MetadataId" : name;
            found = items.FirstOrDefault(item => (string?)item[property] == value);
        }

        return found ?? throw new DataverseError(404, "0x80060888", $"{type} With Id = {key} does not exist.");
    }

    private static string KeyValue(string key, string name) =>
        key.Split('=', 2) is [var column, var literal] && column == name ? ODataFilter.Text(literal) : throw DataverseError.Syntax();

    private static bool Is(JsonObject item, string type) => ((string?)item["@odata.type"])?.EndsWith("." + type, StringComparison.Ordinal) == true;

    private static JsonArray Shape(IEnumerable<JsonObject> items, Dictionary<string, string> options, bool cast)
    {
        if (options.TryGetValue("$filter", out var filter))
        {
            var test = ODataFilter.Parse(filter);
            items = items.Where(item => test(new JsonTarget(item)));
        }
        if (options.TryGetValue("$top", out var top)) items = items.Take(ODataText.Positive("$top", top));
        return new JsonArray([.. items.Select(item => (JsonNode)Shape(item, options, cast))]);
    }

    /// <summary>Applies $select and $expand to one object.</summary>
    private static JsonObject Shape(JsonObject item, Dictionary<string, string> options, bool cast)
    {
        var expanded = options.TryGetValue("$expand", out var expand) ? ODataText.Split(expand, ',').Select(ODataText.Expand).ToDictionary(e => e.Name, e => e.Options) : [];
        var select = options.GetValueOrDefault("$select")?.Split(',', StringSplitOptions.TrimEntries).ToHashSet();
        var type = ((string?)item["@odata.type"])?.Split('.')[^1] ?? "EntityMetadata";
        foreach (var property in select ?? [])
            if (!item.ContainsKey(property) && !Derived.Contains(property) || !cast && Derived.Contains(property))
                throw DataverseError.NoProperty(property, cast || !type.EndsWith("AttributeMetadata", StringComparison.Ordinal) ? type : "AttributeMetadata");
        foreach (var name in expanded.Keys)
            if (!Collections.Contains(name) && !(cast && name is "OptionSet" or "GlobalOptionSet")) throw DataverseError.NoProperty(name, type);

        var result = new JsonObject();
        foreach (var (name, value) in item)
        {
            if (Collections.Contains(name) || name == "OptionSet")
            {
                if (!expanded.TryGetValue(name, out var inner)) continue;
                result[name] = value is JsonArray list ? Shape(list.OfType<JsonObject>(), inner, false) : value?.DeepClone();
            }
            else if (name == "MetadataId" || (name == "@odata.type" ? !cast : select is null || select.Contains(name))) result[name] = value?.DeepClone();
        }
        return result;
    }

    // ------------------------------------------------------------------------------------------------ documents

    private JsonObject Table(TableModel table) => new()
    {
        ["MetadataId"] = table.MetadataId.ToString("D"),
        ["LogicalName"] = table.Name,
        ["SchemaName"] = table.SchemaName,
        ["EntitySetName"] = table.SetName,
        ["LogicalCollectionName"] = table.SetName,
        ["ObjectTypeCode"] = TypeCode(table.Name),
        ["PrimaryIdAttribute"] = table.Id,
        ["PrimaryNameAttribute"] = table.PrimaryName,
        ["OwnershipType"] = table.IsIntersect ? "None" : table.UserOwned ? "UserOwned" : "OrganizationOwned",
        ["TableType"] = table.Kind,
        ["ChangeTrackingEnabled"] = table.ChangeTrackingEnabled,
        ["IsOptimisticConcurrencyEnabled"] = table.IsIntersect ? false : table.IsVague ? null : table.OptimisticConcurrencyEnabled,
        ["HasNotes"] = table.HasNotes,
        ["IsIntersect"] = table.IsIntersect,
        ["IsActivity"] = table.IsActivity,
        ["Privileges"] = new JsonArray([.. Enum.GetNames<Rights>().Where(right => right is not (nameof(Rights.None) or nameof(Rights.All)))
            .Where(_ => !table.IsIntersect && !table.HasNoPrivileges)
            .Select(right => (JsonNode)new JsonObject { ["Name"] = Principal.PrivilegeName(Enum.Parse<Rights>(right), table), ["PrivilegeType"] = right })]),
        ["IsCustomEntity"] = table.Name.Contains('_', StringComparison.Ordinal),
        ["Attributes"] = new JsonArray([.. table.Columns.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => (JsonNode)Column(table, c))]),
        ["Keys"] = new JsonArray([.. table.Keys.Select(k => (JsonNode)new JsonObject
        {
            ["MetadataId"] = StableId.For($"key/{table.Name}/{k.SchemaName}").ToString("D"),
            ["LogicalName"] = k.SchemaName.ToLowerInvariant(),
            ["SchemaName"] = k.SchemaName,
            ["EntityLogicalName"] = table.Name,
            ["KeyAttributes"] = new JsonArray([.. k.Columns.Select(c => (JsonNode)c)]),
            ["EntityKeyIndexStatus"] = "Active",
        })]),
        ["ManyToOneRelationships"] = List(d.OneToManyList.Where(r => r.Referencing == table.Name).Select(Relationship)),
        ["OneToManyRelationships"] = List(d.OneToManyList.Where(r => r.Referenced == table.Name).Select(Relationship)),
        ["ManyToManyRelationships"] = List(d.ManyToManyList.Where(r => r.First == table.Name || r.Second == table.Name).Select(Relationship)),
    };

    internal static int TypeCodeOf(string table) => TypeCode(table);

    /// <summary>Microsoft's numbers for its own tables. Custom tables have one from 10,000 on, which differs between environments.</summary>
    private static int TypeCode(string table) => table switch
    {
        "account" => 1,
        "contact" => 2,
        "annotation" => 5,
        "systemuser" => 8,
        "appointment" => 4201,
        "email" => 4202,
        "task" => 4212,
        "team" => 9,
        "businessunit" => 10,
        "organization" => 1019,
        "role" => 1036,
        _ => 10_000 + (StableId.For($"type/{table}").ToByteArray()[0] << 8) + StableId.For($"type/{table}").ToByteArray()[1],
    };

    /// <summary>Inside a table the type of a relationship is clear, so the answer does not name it.</summary>
    private static JsonArray List(IEnumerable<JsonObject> relationships) => new([.. relationships.Select(r =>
    {
        r.Remove("@odata.type");
        return (JsonNode)r;
    })]);

    private static JsonObject Column(TableModel table, ColumnModel column)
    {
        var (kind, type) = column.Type switch
        {
            ColumnType.Text => ("String", "StringAttributeMetadata"),
            ColumnType.Memo => ("Memo", "MemoAttributeMetadata"),
            ColumnType.Integer => ("Integer", "IntegerAttributeMetadata"),
            ColumnType.BigInt => ("BigInt", "BigIntAttributeMetadata"),
            ColumnType.Decimal => ("Decimal", "DecimalAttributeMetadata"),
            ColumnType.Double => ("Double", "DoubleAttributeMetadata"),
            ColumnType.Boolean => ("Boolean", "BooleanAttributeMetadata"),
            ColumnType.DateTime or ColumnType.DateOnly => ("DateTime", "DateTimeAttributeMetadata"),
            ColumnType.Choice => ("Picklist", "PicklistAttributeMetadata"),
            ColumnType.Choices => ("Virtual", "MultiSelectPicklistAttributeMetadata"),
            ColumnType.State => ("State", "StateAttributeMetadata"),
            ColumnType.Status => ("Status", "StatusAttributeMetadata"),
            ColumnType.Guid => ("Uniqueidentifier", "UniqueIdentifierAttributeMetadata"),
            _ => (column.Name == "ownerid" ? "Owner" : column.Name == "parentcustomerid" && table.Name == "contact" ? "Customer" : "Lookup", "LookupAttributeMetadata"),
        };
        var json = new JsonObject
        {
            ["@odata.type"] = $"#{Crm}{type}",
            ["MetadataId"] = column.MetadataId.ToString("D"),
            ["LogicalName"] = column.Name,
            ["SchemaName"] = column.SchemaName,
            ["EntityLogicalName"] = table.Name,
            ["AttributeType"] = kind,
            ["AttributeTypeName"] = new JsonObject { ["Value"] = (column.Type == ColumnType.Choices ? "MultiSelectPicklist" : kind) + "Type" },
            ["AttributeOf"] = null,
            ["IsPrimaryId"] = column.Name == table.Id,
            ["IsPrimaryName"] = column.Name == table.PrimaryName,
            ["IsValidForRead"] = true,
            ["IsValidForCreate"] = column.Writable,
            ["IsValidForUpdate"] = column.Writable && column.Name != table.Id,
            ["IsSecured"] = column.Secured,
            ["RequiredLevel"] = new JsonObject { ["Value"] = column.Name == table.Id ? "SystemRequired" : "None", ["CanBeChanged"] = true,
                ["ManagedPropertyLogicalName"] = "canmodifyrequirementlevelsettings" },
        };
        switch (column.Type)
        {
            case ColumnType.Lookup:
                json["Targets"] = new JsonArray([.. column.Targets.Where(t => !table.IsVague || !t.Contains('_', StringComparison.Ordinal)).Select(t => (JsonNode)t)]);
                break;
            case ColumnType.Text or ColumnType.Memo:
                json["MaxLength"] = column.MaxLength;
                break;
            case ColumnType.Decimal:
                json["Precision"] = column.Precision;
                break;
            case ColumnType.DateTime or ColumnType.DateOnly:
                json["Format"] = column.Type == ColumnType.DateOnly ? "DateOnly" : "DateAndTime";
                json["DateTimeBehavior"] = new JsonObject { ["Value"] = column.Type == ColumnType.DateOnly ? "DateOnly" : "UserLocal" };
                break;
            case ColumnType.Boolean:
                json["OptionSet"] = new JsonObject { ["FalseOption"] = Option(0, column.Labels[0]), ["TrueOption"] = Option(1, column.Labels[1]) };
                break;
            case ColumnType.Choice or ColumnType.Choices or ColumnType.State or ColumnType.Status:
                json["OptionSet"] = new JsonObject { ["Options"] = new JsonArray([.. column.Labels.Select(l => (JsonNode)Option(l.Key, l.Value))]) };
                break;
        }
        return json;

        static JsonObject Option(int value, string label) => new()
        {
            ["Value"] = value, ["Label"] = new JsonObject { ["UserLocalizedLabel"] = new JsonObject { ["Label"] = label, ["LanguageCode"] = 1033 } },
        };
    }

    private JsonObject Relationship(OneToMany r)
    {
        var json = new JsonObject
        {
            ["@odata.type"] = $"#{Crm}OneToManyRelationshipMetadata",
            ["MetadataId"] = StableId.For($"relationship/{r.SchemaName}/{r.Referenced}").ToString("D"),
            ["SchemaName"] = r.SchemaName,
            ["RelationshipType"] = "OneToManyRelationship",
            ["ReferencedEntity"] = r.Referenced,
            ["ReferencedAttribute"] = d.Tables.GetValueOrDefault(r.Referenced)?.Id ?? r.Referenced + "id",
            ["ReferencingEntity"] = r.Referencing,
            ["ReferencingAttribute"] = r.Column,
            ["ReferencingEntityNavigationPropertyName"] = r.Navigation,
            ["ReferencedEntityNavigationPropertyName"] = r.CollectionNavigation,
            ["IsHierarchical"] = r.Hierarchical,
        };
        var cascade = new JsonObject();
        foreach (var name in new[] { "Assign", "Delete", "Archive", "Merge", "Reparent", "Share", "Unshare", "RollupView" })
            cascade[name] = name == "Delete" ? r.OnDelete.ToString() : "NoCascade";
        json["CascadeConfiguration"] = cascade;
        return json;
    }

    private static JsonObject Relationship(ManyToMany r) => new()
    {
        ["@odata.type"] = $"#{Crm}ManyToManyRelationshipMetadata",
        ["MetadataId"] = StableId.For($"relationship/{r.SchemaName}").ToString("D"),
        ["SchemaName"] = r.SchemaName,
        ["RelationshipType"] = "ManyToManyRelationship",
        ["Entity1LogicalName"] = r.First,
        ["Entity2LogicalName"] = r.Second,
        ["IntersectEntityName"] = r.Intersect,
        ["Entity1IntersectAttribute"] = r.FirstColumn,
        ["Entity2IntersectAttribute"] = r.SecondColumn,
        ["Entity1NavigationPropertyName"] = r.SchemaName,
        ["Entity2NavigationPropertyName"] = r.SchemaName,
    };
}
