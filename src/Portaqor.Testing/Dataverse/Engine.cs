using System.Buffers;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Portaqor.Testing;

/// <summary>Runs one operation of the Web API. The caller holds the lock of the store.</summary>
internal sealed partial class Engine(FakeDataverse d)
{
    /// <summary>The request that runs now, so that an event can name its tag.</summary>
    public ApiRequest? Current { get; private set; }

    public ApiResponse Execute(ApiRequest request)
    {
        Current = request;
        try
        {
            if (request.Preferences.Refused) throw new DataverseError(400, "0x80060888", "Invalid prefer header");
            var response = d.Store.Atomic(() => Route(request), r => r.Status < 400 || r.Kept);
            if (request.Preferences.Applied.Count > 0) response.Headers["Preference-Applied"] = string.Join(", ", request.Preferences.Applied);
            return response;
        }
        catch (DataverseError error)
        {
            return ApiResponse.Error(error, request.Preferences);
        }
        finally
        {
            Current = null;
        }
    }

    private ApiResponse Route(ApiRequest request)
    {
        foreach (var option in request.Query.Keys)
            if (option.StartsWith('$') && !Options.Contains(option)) throw DataverseError.Syntax($"The query parameter {option} is not supported");

        var segments = ODataText.Split(request.Path.TrimEnd('/'), '/');
        var (name, key) = Segment(segments[0]);
        switch (name)
        {
            case "WhoAmI" or "RetrieveVersion" or "RetrieveAadUserRoles" or "RetrieveRolePrivilegesRole":
                return request.Method == "GET" ? Function(request, name, key) : throw DataverseError.NoResource(d.Api + request.Path);
            case "EntityDefinitions" or "RelationshipDefinitions":
                return request.Method == "GET" ? new Metadata(d).Get(request, segments) : throw DataverseError.NotSimulated("changes of metadata");
            case "InitializeAnnotationBlocksUpload" or "UploadBlock" or "CommitAnnotationBlocksUpload" or "InitializeAnnotationBlocksDownload" or "DownloadBlock":
                return request.Method == "POST" ? Note(request, name) : throw DataverseError.NoResource(d.Api + request.Path);
        }
        if (key is null && segments.Count == 1 && request.Method == "POST" && d.Actions.TryGetValue(name, out var action))
            return action(request.Json(name)) is { } answer ? ApiResponse.Json(answer) : new ApiResponse(204);

        var table = d.TableForSet(name) ?? throw DataverseError.NoSegment(name);
        if (key is null)
            return (request.Method, segments.Count) switch
            {
                ("GET", 1) => List(request, table, null),
                ("GET", 2) when segments[1] == "$count" => new ApiResponse(200, "\uFEFF" + CountRows(request, table), "text/plain"),
                ("POST", 1) => Create(request, table),
                ("POST", 2) => Bulk(request, table, segments[1].Replace("Microsoft.Dynamics.CRM.", "", StringComparison.Ordinal)),
                _ => throw DataverseError.NoResource(d.Api + request.Path),
            };
        if (key.Length == 0 || key.Contains('+', StringComparison.Ordinal)) return ApiResponse.Html(404, "404 - File or directory not found.");
        if (key.Contains('/', StringComparison.Ordinal)) throw DataverseError.Syntax();
        // Microsoft: these characters are refused in a key value, also when they are encoded.
        if (key.AsSpan().ContainsAny(Refused)) return ApiResponse.Html(400, "Runtime Error");
        var target = Resolve(table, key);
        if (segments.Count == 1)
            return request.Method switch
            {
                "GET" => One(request, target),
                "PATCH" => Patch(request, target),
                "DELETE" => DeleteRow(request, target),
                _ => throw DataverseError.NoResource(d.Api + request.Path),
            };
        if (segments.Count == 2 && table.Name == "systemuser" && segments[1].StartsWith("Microsoft.Dynamics.CRM.", StringComparison.Ordinal))
            return UserFunction(request, target, segments[1]["Microsoft.Dynamics.CRM.".Length..]);
        return Navigation(request, target, segments);
    }

    private static readonly SearchValues<char> Refused = SearchValues.Create("<>*%&:\\?");

    private static readonly HashSet<string> Options =
        ["$select", "$filter", "$orderby", "$top", "$count", "$expand", "$skiptoken", "$deltatoken", "$id"];

    // ------------------------------------------------------------------------------------------------ addresses

    /// <summary>A row in an address: by ID or by alternate key. The row may be missing.</summary>
    private sealed record Target(TableModel Table, DataverseRow? Row, Guid? Id, Dictionary<string, object?> Key, string Text)
    {
        public DataverseRow Require() => Row ?? throw (Id is { } id ? DataverseError.NotFound(Table.Name, id) : DataverseError.KeyNotFound(Table.Name));
    }

    /// <summary>Splits <c>name(key)</c>. The key is null when there are no brackets.</summary>
    internal static (string Name, string? Key) Segment(string segment)
    {
        var open = segment.IndexOf('(', StringComparison.Ordinal);
        if (open < 0) return (segment, null);
        return segment[^1] == ')' ? (segment[..open], segment[(open + 1)..^1]) : throw DataverseError.Syntax();
    }

    private Target Resolve(TableModel table, string key)
    {
        if (Guid.TryParse(key, out var id)) return new Target(table, d.Store.Find(table.Name, id), id, [], $"{table.SetName}({id})");
        var values = new Dictionary<string, object?>();
        foreach (var part in ODataText.Split(key, ','))
        {
            // Aliases such as "@k" were refused in every form.
            if (part.Split('=', 2) is not [var name, var literal] || literal.StartsWith('@')) throw DataverseError.Syntax();
            var column = table.Columns.Values.FirstOrDefault(c => c.Property == name || c.Name == name) ?? throw NoKey();
            values[column.Name] = Values.FromText(table, column, ODataFilter.Text(literal));
        }
        if (values.Count == 1 && values.TryGetValue(table.Id, out var own)) return Resolve(table, ((Guid)own!).ToString());
        if (!table.Keys.Any(k => k.Columns.Order().SequenceEqual(values.Keys.Order()))) throw NoKey();
        var row = d.Store.All(table.Name).FirstOrDefault(r => values.All(v => Values.Equals(r[v.Key], v.Value)));
        return new Target(table, row, null, values, $"{table.SetName}({key})");

        DataverseError NoKey() => DataverseError.Syntax($"The key in the request URI is not valid for resource 'Microsoft.Dynamics.CRM.{table.Name}'. Ensure that the " +
            $"names and number of key properties match the declared or alternate key properties for the resource 'Microsoft.Dynamics.CRM.{table.Name}'.");
    }

    /// <summary>A row named in a body: <c>/accounts(id)</c>, <c>accounts(key='x')</c> or a full address.</summary>
    private Target ResolveAddress(string address)
    {
        var text = Uri.UnescapeDataString(address);
        var at = text.IndexOf("/api/data/v", StringComparison.Ordinal);
        if (at >= 0) text = text[(text.IndexOf('/', at + 11) + 1)..];
        var (name, key) = Segment(text.TrimStart('/'));
        var table = d.TableForSet(name);
        if (table is null || key is null)
            throw DataverseError.Syntax($"URL was not parsed due to an ODataUnrecognizedPathException. Resource not found for the segment '{name}' provided in the URL.");
        return Resolve(table, key);
    }

    /// <summary>What a navigation property leads to.</summary>
    private (OneToMany? Lookup, OneToMany? Collection, ManyToMany? Many) Navigate(TableModel table, string name)
    {
        var found = (d.OneToManyList.Find(r => r.Referencing == table.Name && r.Navigation == name),
            d.OneToManyList.Find(r => r.Referenced == table.Name && r.CollectionNavigation == name),
            d.ManyToManyList.Find(r => r.SchemaName == name && (r.First == table.Name || r.Second == table.Name)));
        return found == default ? throw DataverseError.NoProperty(name, table.Name) : found;
    }

    /// <summary>Rows at the other end of a navigation property, without those the caller may not read.</summary>
    private IEnumerable<DataverseRow> Follow(DataverseRow row, string navigation, Principal? principal)
    {
        var (lookup, collection, many) = Navigate(row.Table, navigation);
        IEnumerable<DataverseRow?> rows;
        if (lookup is not null)
        {
            // Several target tables share one lookup column; each has its own navigation property.
            var value = row[lookup.Column] is Reference reference && d.OneToManyList.Exists(r => r.Referencing == row.Table.Name && r.Navigation == navigation
                && r.Referenced == reference.Table) ? reference : default(Reference?);
            rows = value is { } to ? [d.Store.Find(to.Table, to.Id)] : [];
        }
        else if (collection is not null) rows = d.Store.Where(d.Tables[collection.Referencing], collection.Column, row.Id);
        else
        {
            var first = many!.First == row.Table.Name;
            var (own, far, other) = first ? (many.FirstColumn, many.SecondColumn, many.Second) : (many.SecondColumn, many.FirstColumn, many.First);
            rows = d.Store.Where(d.Tables[many.Intersect], own, row.Id).Select(link => d.Store.Find(other, (Guid)link[far]!));
        }
        return rows.OfType<DataverseRow>().Where(r => principal?.May(Rights.Read, r) != false);
    }

    private TableModel FarTable(TableModel table, string navigation)
    {
        var (lookup, collection, many) = Navigate(table, navigation);
        return d.Tables[lookup?.Referenced ?? collection?.Referencing ?? (many!.First == table.Name ? many.Second : many.First)];
    }

    // ------------------------------------------------------------------------------------------------ reading

    private sealed class RowTarget(Engine engine, DataverseRow row) : IFilterTarget
    {
        private (DataverseRow? Row, TableModel Table, ColumnModel Column) Find(string path)
        {
            var parts = path.Split('/');
            var (current, table) = ((DataverseRow?)row, row.Table);
            foreach (var part in parts[..^1])
            {
                table = engine.FarTable(table, part);
                current = current is null ? null : engine.Follow(current, part, null).FirstOrDefault();
            }
            return (current, table, Column(table, parts[^1]));
        }

        public object? Value(string path)
        {
            var (found, _, column) = Find(path);
            return found?[column.Name];
        }

        public object? Convert(string path, string literal)
        {
            var (_, table, column) = Find(path);
            return Values.FromText(table, column, literal);
        }

        public IEnumerable<IFilterTarget> Members(string path) => engine.Follow(row, path, null).Select(r => new RowTarget(engine, r));
    }

    private static ColumnModel Column(TableModel table, string property) =>
        table.Columns.Values.FirstOrDefault(c => c.Property == property || c.Name == property) ?? throw DataverseError.NoProperty(property, table.Name);

    private JsonObject Write(ApiRequest request, DataverseRow row, Dictionary<string, string> options)
    {
        var writer = new RowWriter(d, request.Preferences);
        var json = new JsonObject();
        if (!row.Table.IsIntersect) json["@odata.etag"] = row.ETag;
        var select = options.GetValueOrDefault("$select");
        var columns = string.IsNullOrEmpty(select) ? row.Table.Columns.Values
            : select.Split(',', StringSplitOptions.TrimEntries).Select(name => Column(row.Table, name)).Prepend(row.Table.Columns[row.Table.Id]).Distinct();
        foreach (var column in columns) writer.Column(json, column, row[column.Name], null, null);
        if (options.TryGetValue("$expand", out var expand))
            foreach (var part in ODataText.Split(expand, ','))
            {
                var (navigation, inner) = ODataText.Expand(part);
                request.Principal.Demand(Rights.Read, FarTable(row.Table, navigation));
                var rows = Select(Follow(row, navigation, request.Principal), inner).Select(r => Write(request, r, inner));
                json[navigation] = Navigate(row.Table, navigation).Lookup is not null ? rows.FirstOrDefault() : new JsonArray([.. rows]);
            }
        return json;
    }

    /// <summary>Applies $filter, $orderby and $top.</summary>
    private List<DataverseRow> Select(IEnumerable<DataverseRow> rows, Dictionary<string, string> options)
    {
        if (options.TryGetValue("$filter", out var filter))
        {
            var test = ODataFilter.Parse(filter);
            rows = rows.Where(row => test(new RowTarget(this, row)));
        }
        var result = rows.ToList();
        var orders = (options.GetValueOrDefault("$orderby") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(o => o.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        result.Sort((a, b) =>
        {
            foreach (var order in orders)
            {
                var column = Column(a.Table, order[0]).Name;
                var compared = Values.Compare(a[column], b[column]);
                if (compared != 0) return order is [_, "desc"] ? -compared : compared;
            }
            return a.Id.CompareTo(b.Id);
        });
        return options.TryGetValue("$top", out var top) ? [.. result.Take(ODataText.Positive("$top", top))] : result;
    }

    private int CountRows(ApiRequest request, TableModel table)
    {
        request.Principal.Demand(Rights.Read, table);
        return Select(d.Store.All(table.Name).Where(row => request.Principal.May(Rights.Read, row)), request.Query).Count;
    }

    private ApiResponse List(ApiRequest request, TableModel table, IEnumerable<DataverseRow>? source)
    {
        if (source is null && request.Query.TryGetValue("fetchXml", out var fetch))
            return ApiResponse.Json(new FetchXml(d, request.Principal, table, fetch).Run(request.Preferences));
        request.Principal.Demand(Rights.Read, table);
        if (source is null && (request.Preferences.TrackChanges || request.Query.ContainsKey("$deltatoken"))) return Changes(request, table);

        if (request.Query.TryGetValue("$select", out var select))
            foreach (var name in select.Split(',', StringSplitOptions.TrimEntries)) Column(table, name);
        if (request.Query.TryGetValue("$expand", out var expand))
            foreach (var part in ODataText.Split(expand, ',')) Navigate(table, ODataText.Expand(part).Name);
        if (request.Query.TryGetValue("$filter", out var filter)) ODataFilter.Parse(filter)(new RowTarget(this, new DataverseRow(table, Guid.Empty, 0, [])));

        var limited = request.Query.TryGetValue("$top", out var top) ? ODataText.Positive("$top", top) : int.MaxValue;
        var all = Select(source ?? d.Store.All(table.Name).Where(row => request.Principal.May(Rights.Read, row)), request.Query.Where(o => o.Key != "$top").ToDictionary());
        var rows = all.Take(limited).ToList();
        var skip = int.TryParse(request.Query.GetValueOrDefault("$skiptoken"), CultureInfo.InvariantCulture, out var token) ? token : 0;
        var size = Math.Min(request.Preferences.PageSize ?? d.Limits.PageSize, d.Limits.PageSize);
        var result = Collection(table);
        if (request.Query.GetValueOrDefault("$count") == "true") result["@odata.count"] = Math.Min(all.Count, 5000);
        result["value"] = new JsonArray([.. rows.Skip(skip).Take(size).Select(row => (JsonNode)Write(request, row, request.Query))]);
        if (rows.Count > skip + size) result["@odata.nextLink"] = Link(request, table, "$skiptoken", (skip + size).ToString(CultureInfo.InvariantCulture));
        return ApiResponse.Json(result);
    }

    private JsonObject Collection(TableModel table, string suffix = "") => new() { ["@odata.context"] = $"{d.Api}$metadata#{table.SetName}{suffix}" };

    /// <summary>The address of the same request with another token.</summary>
    private string Link(ApiRequest request, TableModel table, string option, string value) =>
        $"{d.Api}{table.SetName}?" + string.Join('&', request.RawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !Uri.UnescapeDataString(p).StartsWith("$skiptoken=", StringComparison.Ordinal) && !Uri.UnescapeDataString(p).StartsWith("$deltatoken=", StringComparison.Ordinal))
            .Append($"{option}={Uri.EscapeDataString(value)}"));

    private ApiResponse Changes(ApiRequest request, TableModel table)
    {
        if (!table.ChangeTrackingEnabled) throw new DataverseError(400, "0x80072491", $"Entity {table.Name} isn't enabled for change tracking.");
        foreach (var option in new[] { "$filter", "$orderby", "$top", "$expand" })
            if (request.Query.ContainsKey(option))
                throw new DataverseError(501, "0x8006088a", $"The \"{option}\" query parameter isn't supported when Change Tracking is enabled.");

        // A page token holds: version at the start of this reading, version it began after, last version on the page. A row that changes between
        // two pages is left out here and comes with the next delta.
        var now = d.Store.Version;
        var (since, after) = ((long?)null, 0L);
        if (request.Query.TryGetValue("$deltatoken", out var delta))
        {
            if (delta.Split('!', 2) is not [var version, var epoch] || !long.TryParse(version, CultureInfo.InvariantCulture, out var number))
                throw DataverseError.Condition($"Unable to parse the data token: {delta}");
            if (epoch != d.TrackingEpoch || number > now)
                throw new DataverseError(400, "0x80044352", "Version stamp associated with the client has expired. Please perform a full sync.");
            since = number;
        }
        if (request.Query.TryGetValue("$skiptoken", out var skip) && skip.Split('!') is [var start, var from, var last])
        {
            now = long.Parse(start, CultureInfo.InvariantCulture);
            since = from.Length == 0 ? null : long.Parse(from, CultureInfo.InvariantCulture);
            after = long.Parse(last, CultureInfo.InvariantCulture);
        }

        var changed = d.Store.All(table.Name).Where(row => since is null || row.Version > since)
            .Select(row => (row.Version, Json: (Func<JsonObject>)(() => Write(request, row, request.Query))));
        var deleted = d.Store.Deleted.Where(t => since is not null && t.Table == table.Name && t.Version > since && d.Store.Find(t.Table, t.Id) is null)
            .DistinctBy(t => t.Id).Select(t => (t.Version, Json: (Func<JsonObject>)(() => new JsonObject
            {
                ["@odata.context"] = $"{d.Api}$metadata#{table.SetName}/$deletedEntity", ["id"] = t.Id.ToString("D"), ["reason"] = "deleted",
            })));
        var all = changed.Concat(deleted).Where(c => c.Version > after && c.Version <= now).OrderBy(c => c.Version).ToList();
        var size = Math.Min(request.Preferences.PageSize ?? d.Limits.PageSize, d.Limits.PageSize);

        var result = Collection(table, since is null ? "" : "/$delta");
        if (all.Count <= size) result["@odata.deltaLink"] = Link(request, table, "$deltatoken", $"{now}!{d.TrackingEpoch}");
        result["value"] = new JsonArray([.. all.Take(size).Select(c => (JsonNode)c.Json())]);
        if (all.Count > size) result["@odata.nextLink"] = Link(request, table, "$skiptoken", $"{now}!{since}!{all[size - 1].Version}");
        return ApiResponse.Json(result);
    }

    private ApiResponse One(ApiRequest request, Target target)
    {
        var row = target.Require();
        request.Principal.Demand(Rights.Read, row);
        if (request.Headers.GetValueOrDefault("If-None-Match") == row.ETag) return new ApiResponse(304);
        return Entity(request, row, 200);
    }

    private ApiResponse Entity(ApiRequest request, DataverseRow row, int status)
    {
        var json = Write(request, row, request.Query);
        json.Insert(0, "@odata.context", $"{d.Api}$metadata#{row.Table.SetName}/$entity");
        var response = ApiResponse.Json(json, status);
        if (!row.Table.IsIntersect) response.Headers["ETag"] = row.ETag;
        return response;
    }

    // ------------------------------------------------------------------------------------------------ below one row

    private ApiResponse Navigation(ApiRequest request, Target target, List<string> segments)
    {
        var row = target.Require();
        var (name, key) = Segment(segments[1]);
        var reference = segments is [_, _, "$ref"];
        if (request.Method == "GET" && segments.Count == 2 && key is null)
        {
            request.Principal.Demand(Rights.Read, row);
            if (row.Table.Columns.Values.FirstOrDefault(c => c.Property == name) is { } column)
                return row[column.Name] is null ? new ApiResponse(204) : ApiResponse.Json(new JsonObject
                {
                    ["@odata.context"] = $"{d.Api}$metadata#{target.Text}/{name}", ["value"] = Values.ToJson(row[column.Name]),
                });
            var far = FarTable(row.Table, name);
            request.Principal.Demand(Rights.Read, far);
            var rows = Follow(row, name, request.Principal);
            if (Navigate(row.Table, name).Lookup is null) return List(request, far, rows);
            return rows.FirstOrDefault() is { } one ? Entity(request, one, 200) : new ApiResponse(204);
        }
        if (!reference || request.Method is not ("POST" or "PUT" or "DELETE")) throw DataverseError.NotSimulated($"{request.Method} {request.Path}");

        var (lookup, collection, many) = Navigate(row.Table, name);
        Target? other = null;
        if (key is not null) other = Resolve(FarTable(row.Table, name), key);
        else if (request.Query.TryGetValue("$id", out var id)) other = ResolveAddress(id);
        else if (request.Method != "DELETE")
        {
            var address = (string?)request.Json("")["@odata.id"] ?? throw DataverseError.Syntax();
            if (!Uri.TryCreate(address, UriKind.Absolute, out _))
                throw DataverseError.Payload("", $"Microsoft.OData.ODataException: A relative URI value '{address}' was specified in the payload, but the odata.context " +
                    "annotation is missing from the payload. The payload must only contain absolute URIs or the odata.context annotation must be on the payload.");
            other = ResolveAddress(address);
        }

        var set = request.Method != "DELETE";
        if (lookup is not null)
        {
            Change(request, row, new Dictionary<string, object?> { [lookup.Column] = set ? new Reference(other!.Table.Name, other.Require().Id) : null });
            return new ApiResponse(204);
        }
        var far2 = (other ?? throw DataverseError.Syntax()).Require();
        if (collection is not null)
        {
            Change(request, far2, new Dictionary<string, object?> { [collection.Column] = set ? new Reference(row.Table.Name, row.Id) : null });
            return new ApiResponse(204);
        }
        request.Principal.Demand(Rights.Append, row);
        request.Principal.Demand(Rights.AppendTo, far2);
        if (request.Principal.IsPortalUser)
        {
            // Observed: both are asked of both rows.
            request.Principal.Demand(Rights.AppendTo, row);
            request.Principal.Demand(Rights.Append, far2);
        }
        var (first, second) = many!.First == row.Table.Name ? (row.Id, far2.Id) : (far2.Id, row.Id);
        if (set) Associate(many, first, second, request.Principal.Id, many.First != row.Table.Name);
        else Disassociate(many, first, second, request.Principal.Id, many.First != row.Table.Name);
        return new ApiResponse(204);
    }

    /// <summary>Links two rows. Linking twice is no error, as observed. <paramref name="fromSecond"/> says that the request named the second row in its address.</summary>
    public void Associate(ManyToMany relationship, Guid first, Guid second, Guid user, bool fromSecond = false)
    {
        if (d.Store.Find(relationship.First, first) is null) throw DataverseError.NotFound(relationship.First, first);
        if (d.Store.Find(relationship.Second, second) is null) throw DataverseError.NotFound(relationship.Second, second);
        if (LinkRow(relationship, first, second) is not null) return;
        d.Store.Put(d.Tables[relationship.Intersect], Guid.NewGuid(), new() { [relationship.FirstColumn] = first, [relationship.SecondColumn] = second });
        d.Linked("Associate", relationship, first, second, user, fromSecond);
    }

    public void Disassociate(ManyToMany relationship, Guid first, Guid second, Guid user, bool fromSecond = false)
    {
        if (LinkRow(relationship, first, second) is not { } row) return;
        d.Store.Remove(row);
        d.Linked("Disassociate", relationship, first, second, user, fromSecond);
    }

    private DataverseRow? LinkRow(ManyToMany relationship, Guid first, Guid second)
    {
        var table = d.Tables[relationship.Intersect];
        var links = d.Store.Where(table, relationship.FirstColumn, first);
        // A web role can have thousands of members while each contact holds only a few roles.
        if (links.Count > 1)
        {
            var reverse = d.Store.Where(table, relationship.SecondColumn, second);
            if (reverse.Count < links.Count) return Find(reverse, relationship.FirstColumn, first);
        }
        return Find(links, relationship.SecondColumn, second);

        static DataverseRow? Find(IReadOnlyList<DataverseRow> rows, string column, Guid id)
        {
            for (var i = 0; i < rows.Count; i++)
                if ((Guid)rows[i][column]! == id) return rows[i];
            return null;
        }
    }

    [GeneratedRegex("^W/\"[0-9]+\"$")]
    private static partial Regex RowVersion();
}
