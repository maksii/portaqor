using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Portaqor.Testing;

/// <summary>One FetchXML query: reads the text strictly, then evaluates it against the rows a caller may see.</summary>
internal sealed class FetchXml
{
    private sealed record Attribute(ColumnModel Column, string? Alias);
    private sealed record Order(Link Entity, ColumnModel Column, bool Descending);
    private delegate bool Test(Dictionary<Link, DataverseRow?> rows, DataverseRow row);

    /// <summary>The root entity or a joined table.</summary>
    private sealed class Link(TableModel table)
    {
        public TableModel Table { get; } = table;
        public string Type { get; init; } = "";
        public string From { get; init; } = "";
        public string To { get; init; } = "";
        public string Alias { get; init; } = "";
        public List<Attribute> Attributes { get; } = [];
        public List<Link> Joins { get; } = [];
        public List<Test> Tests { get; } = [];
    }

    private readonly FakeDataverse _d;
    private readonly Principal _principal;
    private readonly Dictionary<string, Link> _aliases = [];
    private readonly List<Order> _orders = [];
    private readonly Link _root;
    private readonly bool _distinct, _total, _rawOrder;
    private readonly int? _top;
    private readonly int _page, _count;
    private readonly XElement? _cookie;
    private int _links, _conditions;

    /// <summary>The only rows of the root that can match, when the query names their IDs. It saves looking at all others.</summary>
    private IEnumerable<Guid>? _ids;

    private static readonly HashSet<string> Joined = ["inner", "outer", "natural"];
    private static readonly HashSet<string> InFilter = ["any", "not any", "all", "not all"];
    private static readonly HashSet<string> Outside = ["exists", "in", "matchfirstrowusingcrossapply"];

    // Without the limits it is an answer to compare with, which no caller asks of Dataverse.
    public FetchXml(FakeDataverse dataverse, Principal principal, TableModel set, string text, bool isLimited = true)
    {
        _d = dataverse;
        _principal = principal;
        XElement fetch;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            fetch = XElement.Load(reader);
        }
        catch (XmlException)
        {
            throw new DataverseError(400, "0x80040201", "Invalid XML.");
        }
        if (fetch.Name != "fetch" || fetch.Element("entity") is not { } entity) throw new DataverseError(400, "0x80040201", "Invalid XML.");
        if (fetch.Attribute("aggregate")?.Value == "true") throw DataverseError.NotSimulated("aggregate queries");
        if (fetch.Attribute("datasource") is not null) throw DataverseError.NotSimulated("the attribute datasource");
        _distinct = fetch.Attribute("distinct")?.Value is "true" or "1";
        _total = fetch.Attribute("returntotalrecordcount")?.Value is "true" or "1";
        _rawOrder = fetch.Attribute("useraworderby")?.Value is "true" or "1";
        (_top, _count, _page) = Paging(fetch, _d.Limits.PageSize);
        _cookie = ReadCookie(fetch);

        _root = new Link(Find(entity));
        Read(entity, _root);
        if (isLimited && _links > _d.Limits.Links)
            throw new DataverseError(400, "0x8004430d", $"Number of link entity: {_links} exceed limit {_d.Limits.Links}. isReport=False.");
        if (isLimited && _links + _conditions > _d.Limits.Conditions)
            throw new DataverseError(400, "0x8004430c", "Number of conditions in query exceeded maximum limit.");
        if (_root.Table != set) throw DataverseError.NoProperty(_root.Table.Id, set.Name);
    }

    private static (int? Top, int Count, int Page) Paging(XElement fetch, int limit)
    {
        var top = Number(fetch, "top");
        var count = Number(fetch, "count");
        if (top is not null && (count is not null || fetch.Attribute("page") is not null))
            throw DataverseError.Condition("The top attribute can't be specified with paging attribute count");
        var size = count is null or 0 ? limit : Math.Min(count.Value, limit);
        return (top, size, Math.Max(1, Number(fetch, "page") ?? 1));
    }

    private static int? Number(XElement fetch, string name)
    {
        if (fetch.Attribute(name)?.Value is not { } value) return null;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new DataverseError(400, "0x80040201", "Invalid XML.");
    }

    private static XElement? ReadCookie(XElement fetch)
    {
        if (fetch.Attribute("paging-cookie")?.Value is not { Length: > 0 } cookie) return null;
        try
        {
            return XElement.Parse(cookie);
        }
        catch (XmlException)
        {
            throw new DataverseError(400, "0x80040201", "Malformed XML in the Paging Cookie");
        }
    }

    // ------------------------------------------------------------------------------------------------ reading

    private TableModel Find(XElement element)
    {
        var name = element.Attribute("name")?.Value;
        var table = _d.Tables.GetValueOrDefault(name ?? "") ?? throw new DataverseError(400, "0x80041102",
            $"The entity with a name = '{name}' with namemapping = 'Logical' was not found in the MetadataCache.");
        _principal.Demand(Rights.Read, table);
        return table;
    }

    private static ColumnModel Column(TableModel table, string? name) => table.Find(name ?? "") ?? throw new DataverseError(400, "0x80041103",
        $"'{table.Name}' entity doesn't contain attribute with Name = '{name}' and NameMapping = 'Logical' (look up attribute by name is case-sensitive).");

    private void Read(XElement element, Link link)
    {
        // Joins first: a condition may name the alias of a join that stands after it.
        foreach (var child in element.Elements("link-entity"))
        {
            var joined = ReadLink(child, link);
            if (joined.Type is "inner" or "outer" or "natural") link.Joins.Add(joined);
            else link.Tests.Add(Exists(joined));
        }
        foreach (var child in element.Elements())
            switch (child.Name.LocalName)
            {
                case "link-entity":
                    break;
                case "attribute":
                    link.Attributes.Add(new Attribute(Column(link.Table, child.Attribute("name")?.Value), child.Attribute("alias")?.Value));
                    break;
                case "all-attributes":
                    link.Attributes.AddRange(link.Table.Columns.Values.Select(c => new Attribute(c, null)));
                    break;
                case "order":
                    var target = child.Attribute("entityname") is { } name ? Alias(name.Value) : link;
                    _orders.Add(new Order(target, Column(target.Table, child.Attribute("attribute")?.Value), child.Attribute("descending")?.Value is "true" or "1"));
                    break;
                case "filter":
                    if (ReadFilter(child, link, link == _root) is { } test) link.Tests.Add(test);
                    break;
                default:
                    throw new DataverseError(400, "0x80040201", "Invalid XML.");
            }
    }

    private Link ReadLink(XElement element, Link parent)
    {
        var number = ++_links;
        var type = element.Attribute("link-type")?.Value ?? "inner";
        var filter = element.Parent!.Name == "filter";
        if (!Joined.Contains(type) && !InFilter.Contains(type) && !Outside.Contains(type))
            throw new DataverseError(400, "0x80041117", "Invalid link-type specified, valid values are: 'natural', 'inner', 'in', " +
                $"'matchfirstrowusingcrossapply','exists' and 'outer'. link-type = {type} NodeXml = ");
        if (filter && !InFilter.Contains(type))
            throw DataverseError.Syntax($"The link type '{type}' is not allowed inside a filter.");
        var table = Find(element);
        if (element.Attribute("from")?.Value is not { } from || element.Attribute("to")?.Value is not { } to)
            throw new DataverseError(400, "0x80041102", $"No system many-to-many relationship exists between {parent.Table.Name} and {table.Name}.  If attempting to " +
                "link through a custom many-to-many relationship ensure that you provide the from and to attributes.");
        Column(table, from);
        Column(parent.Table, to);
        var link = new Link(table) { Type = type, From = from, To = to, Alias = element.Attribute("alias")?.Value ?? $"{table.Name}{number}" };
        if (Joined.Contains(type)) _aliases[link.Alias] = link;
        Read(element, link);
        return link;
    }

    private Link Alias(string name) =>
        _aliases.GetValueOrDefault(name) ?? throw new DataverseError(400, "0x80041108", $"Link entity with name or alias {name} is not found");

    /// <summary>Null for an empty filter. It restricts nothing, and an "or" that contains one lets every row pass.</summary>
    /// <remarks>
    /// Two faults of the real service, observed there and not on Mirage. A hierarchy operator inside a joined table fails, unless the filter around it
    /// is an "or" with several of them. One hierarchy operator beside a join in an "or" behaves like an "and", without an error.
    /// </remarks>
    private Test? ReadFilter(XElement element, Link link, bool always = false)
    {
        var hierarchies = element.Elements("condition").Count(condition => condition.Attribute("operator")?.Value is "under" or "eq-or-under" or "not-under" or "above" or "eq-or-above");
        var isOr = element.Attribute("type")?.Value == "or";
        if (hierarchies > 0 && link != _root && !(isOr && hierarchies > 1)) throw new DataverseError(500, "0x80044150", "Generic SQL error.");
        isOr &= hierarchies != 1 || !element.Elements("link-entity").Any();
        always &= element.Attribute("type")?.Value != "or";
        var tests = new List<Test>();
        foreach (var child in element.Elements())
            tests.Add(child.Name.LocalName switch
            {
                "condition" => ReadCondition(child, link, always),
                "filter" => ReadFilter(child, link, always) ?? ((_, _) => true),
                "link-entity" => Exists(ReadLink(child, link)),
                _ => throw new DataverseError(400, "0x80040201", "Invalid XML."),
            });
        if (tests.Count == 0) return null;
        return isOr ? (rows, row) => tests.Exists(t => t(rows, row)) : (rows, row) => tests.TrueForAll(t => t(rows, row));
    }

    private Test ReadCondition(XElement element, Link link, bool always)
    {
        _conditions++;
        var target = element.Attribute("entityname") is { } name ? Alias(name.Value) : link;
        if (element.Attribute("valueof") is not null) throw DataverseError.NotSimulated("the attribute valueof");
        var column = Column(target.Table, element.Attribute("attribute")?.Value);
        var predicate = Conditions.Compile(_d, target.Table, column, element.Attribute("operator")?.Value ?? "", element.Attribute("value")?.Value,
            [.. element.Elements("value").Select(v => v.Value)]);
        if (always && target == link && column.Name == link.Table.Id && element.Attribute("operator")!.Value is "eq" or "in")
            _ids = [.. (element.Attribute("value") is { } one ? [one.Value] : element.Elements("value").Select(v => v.Value)).Select(Guid.Parse).Distinct()];
        if (target == link) return (_, row) => predicate(row);
        // An outer join without a row has only empty columns.
        return (rows, _) => predicate(rows.GetValueOrDefault(target) ?? new DataverseRow(target.Table, Guid.Empty, 0, []));
    }

    // ------------------------------------------------------------------------------------------------ evaluation

    private Test Exists(Link link) => (_, parent) =>
    {
        if (link.Type is "all" or "not all" && !Related(link, parent).Any()) return false;
        var found = Expand(link, parent).Any();
        return link.Type is "not any" or "all" ? !found : found;
    };

    private IEnumerable<DataverseRow> Related(Link link, DataverseRow? parent)
    {
        if (parent?[link.To] is not { } value) return [];
        var rows = parent.LookupId(link.To) is { } id ? _d.Store.Where(link.Table, link.From, id)
            : _d.Store.All(link.Table.Name).Where(row => Values.Equals(row[link.From], value));
        return rows.Where(row => _principal.May(Rights.Read, row)).Select(_principal.Masked);
    }

    /// <summary>All combinations of rows for a join and the joins below it.</summary>
    private IEnumerable<Dictionary<Link, DataverseRow?>> Expand(Link link, DataverseRow? parent)
    {
        foreach (var row in Related(link, parent))
            foreach (var rows in Below(link, row))
                yield return rows;
    }

    private IEnumerable<Dictionary<Link, DataverseRow?>> Below(Link link, DataverseRow row)
    {
        IEnumerable<Dictionary<Link, DataverseRow?>> all = [new() { [link] = row }];
        foreach (var join in link.Joins)
        {
            var found = Expand(join, row).ToList();
            if (found.Count == 0 && join.Type == "outer") found.Add([]);
            all = all.SelectMany(left => found.Select(right => left.Concat(right).ToDictionary()));
        }
        return all.Where(rows => link.Tests.TrueForAll(test => test(rows, row)));
    }

    /// <summary>Whether the query would return this row.</summary>
    public bool Matches(DataverseRow row) => Below(_root, row).Any();

    public JsonObject Run(Preferences preferences)
    {
        var table = _root.Table;
        var candidates = _ids is null ? _d.Store.All(table.Name) : _ids.Select(id => _d.Store.Find(table.Name, id)).OfType<DataverseRow>();
        var rows = candidates.Where(row => _principal.May(Rights.Read, row)).Select(_principal.Masked).SelectMany(row => Below(_root, row)).ToList();
        rows.Sort(Compare);
        var writer = new RowWriter(_d, preferences);
        // Distinct compares projected values, so it must run before paging. Otherwise only render the page.
        var distinct = _distinct ? rows.Select(row => Write(writer, row)).DistinctBy(json => json.ToJsonString()).ToList() : null;
        var total = distinct?.Count ?? rows.Count;
        var offset = PageOffset(rows, total);
        var count = _top ?? _count;
        var more = _top is null && total - offset > count;
        var values = distinct?.Skip(offset).Take(count) ?? rows.Skip(offset).Take(count).Select(row => Write(writer, row));

        var result = new JsonObject { ["@odata.context"] = $"{_d.Api}$metadata#{table.SetName}" };
        if (_total) result["@odata.count"] = total;
        if (preferences.Annotates("Microsoft.Dynamics.CRM.totalrecordcount"))
        {
            result["@Microsoft.Dynamics.CRM.totalrecordcount"] = _total ? total : -1;
            result["@Microsoft.Dynamics.CRM.totalrecordcountlimitexceeded"] = false;
        }
        foreach (var join in Joins(_root))
            if (preferences.Annotates("OData.Community.Display.V1.CurrentEntityField")) result[$"@{join.Alias}.OData.Community.Display.V1.CurrentEntityField"] = join.To;
        // Observed: the cookie comes when no annotations are asked for, "morerecords" only when it is.
        if (more && KeySet && (!preferences.HasAnnotationPreference || preferences.Annotates("Microsoft.Dynamics.CRM.fetchxmlpagingcookie")))
            result["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = Cookie(rows[offset], rows[offset + count - 1]);
        if (more && preferences.Annotates("Microsoft.Dynamics.CRM.morerecords")) result["@Microsoft.Dynamics.CRM.morerecords"] = true;
        result["value"] = new JsonArray([.. values]);
        return result;
    }

    private int PageOffset(List<Dictionary<Link, DataverseRow?>> rows, int total)
    {
        if (_top is not null) return 0;
        if (_cookie is null || !KeySet) return (int)Math.Clamp((long)(_page - 1) * _count, 0, total);
        // KeySet guarantees that the cookie follows the sort order of the root rows, including the ID tie-breaker.
        var start = 0;
        var end = rows.Count;
        while (start < end)
        {
            var middle = start + (end - start) / 2;
            if (AfterCookie(rows[middle])) end = middle;
            else start = middle + 1;
        }

        return start;
    }

    private static IEnumerable<Link> Joins(Link link) => link.Joins.SelectMany(join => Joins(join).Prepend(join));

    private JsonObject Write(RowWriter writer, Dictionary<Link, DataverseRow?> rows)
    {
        var json = new JsonObject();
        var root = rows[_root]!;
        if (!_root.Table.IsIntersect && !_distinct) json["@odata.etag"] = root.ETag;
        var attributes = _root.Attributes.Count > 0 ? _root.Attributes : [.. _root.Table.Columns.Values.Where(c => c.Name != "versionnumber").Select(c => new Attribute(c, null))];
        if (!_distinct) writer.Column(json, _root.Table.Columns[_root.Table.Id], root[_root.Table.Id], null, null);
        // Observed: a column that only sorts the rows is returned as well.
        foreach (var attribute in attributes.Concat(_orders.Where(o => o.Entity == _root).Select(o => new Attribute(o.Column, null))))
            if (root[attribute.Column.Name] is { } value) writer.Column(json, attribute.Column, value, attribute.Alias, null);
        foreach (var (link, row) in rows)
            if (link != _root && row is not null)
                foreach (var attribute in link.Attributes)
                    if (row[attribute.Column.Name] is { } value) writer.Column(json, attribute.Column, value, attribute.Alias, link.Alias);
        return json;
    }

    /// <summary>FetchXML sorts choices by their label, not by their number, unless the query says otherwise.</summary>
    private object? Sort(ColumnModel column, object? value) =>
        !_rawOrder && value is int number && column.Labels.TryGetValue(number, out var label) ? label : value;

    private int Compare(Dictionary<Link, DataverseRow?> a, Dictionary<Link, DataverseRow?> b)
    {
        foreach (var order in _orders)
        {
            var result = Values.Compare(Sort(order.Column, a.GetValueOrDefault(order.Entity)?[order.Column.Name]), Sort(order.Column, b.GetValueOrDefault(order.Entity)?[order.Column.Name]));
            if (result != 0) return order.Descending ? -result : result;
        }
        return a[_root]!.Id.CompareTo(b[_root]!.Id);
    }

    // ------------------------------------------------------------------------------------------------ paging cookie

    /// <summary>A cookie exists only when all order columns belong to the root entity.</summary>
    private bool KeySet => !_distinct && _orders.TrueForAll(order => order.Entity == _root);

    private IEnumerable<(ColumnModel Column, bool Descending)> CookieColumns =>
        _orders.Select(o => (o.Column, o.Descending)).Append((_root.Table.Columns[_root.Table.Id], false)).DistinctBy(c => c.Item1.Name);

    private string Cookie(Dictionary<Link, DataverseRow?> first, Dictionary<Link, DataverseRow?> last)
    {
        var inner = new XElement("cookie", new XAttribute("page", _page));
        foreach (var (column, _) in CookieColumns)
            inner.Add(new XElement(column.Name, Edge("last", last[_root]![column.Name]), Edge("first", first[_root]![column.Name])));
        var encoded = LowerCaseEscapes(Uri.EscapeDataString(LowerCaseEscapes(Uri.EscapeDataString(inner.ToString(SaveOptions.DisableFormatting)))));
        var next = _page == int.MaxValue ? _page : _page + 1;
        return $"<cookie pagenumber=\"{next}\" pagingcookie=\"{encoded}\" istracking=\"False\" />";

        static XAttribute Edge(string name, object? value) => value is null ? new XAttribute(name + "null", "1")
            : new XAttribute(name, value is Guid or Reference ? $"{{{Values.Text(value).ToUpperInvariant()}}}" : Values.Text(value));
        static string LowerCaseEscapes(string text) => Regex.Replace(text, "%[0-9A-F]{2}", m => m.Value.ToLowerInvariant());
    }

    private bool AfterCookie(Dictionary<Link, DataverseRow?> rows)
    {
        foreach (var (column, descending) in CookieColumns)
        {
            var edge = _cookie!.Element(column.Name) ?? throw new DataverseError(400, "0x80040201", "Malformed XML in the Paging Cookie");
            var last = edge.Attribute("last")?.Value is { } text ? Values.FromText(_root.Table, column, text.Trim('{', '}')) : null;
            var result = Values.Compare(Sort(column, rows[_root]![column.Name]), Sort(column, last));
            if (result != 0) return descending ? result < 0 : result > 0;
        }
        return false;
    }
}
