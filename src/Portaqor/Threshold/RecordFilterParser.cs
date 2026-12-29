using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Portaqor.Configuration;
using Portaqor.Tether;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>
/// Reads the FetchXML that Power Pages stores for one privilege of a generated security role. Microsoft does not document its form, so only the
/// elements, attributes, operators and link types that real portals were seen to write are understood. Anything else makes the whole filter
/// unreadable: a part that is left out or read wrongly could give rows that the portal hides.
/// </summary>
/// <remarks>
/// The one thing that stands for the caller is <c>eq-userid</c> on <c>powerpagesusermapping.systemuser</c>. It is replaced by the ID of the mapped user,
/// because the application user sends the query. A Custom permission brings its own conditions, of which the plain comparisons are understood.
/// </remarks>
internal sealed class RecordFilterParser(ITableCatalog catalog)
{
    /// <summary>Characters of one filter. A filter of a few permissions has some thousand.</summary>
    public const int MostCharacters = 256 * 1024;

    private const int MostDepth = 24;

    private const string Mappings = "powerpagesusermapping";

    private const string Activities = "activitypointer";

    /// <summary>The rows that the filter gives this user, or why it cannot be read.</summary>
    public async ValueTask<(RowPredicate? Where, string? Fault)> ParseAsync(
        EnvironmentRuntime environment, TableInfo table, Guid user, string? fetchXml, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fetchXml)) return (null, "it is empty.");
        if (user == Guid.Empty) return (null, "there is no user to put into it.");
        try
        {
            using var reader = XmlReader.Create(new StringReader(fetchXml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MostCharacters,
                IgnoreWhitespace = true,
            });
            // XDocument would follow any depth.
            while (reader.Read())
            {
                if (reader.Depth > MostDepth) return (null, $"it is nested deeper than {MostDepth} elements.");
            }

            return (await new Walk(catalog, environment, user, cancellationToken).FetchAsync(Load(fetchXml), table), null);
        }
        catch (UnknownForm form)
        {
            return (null, form.Message);
        }
        catch (XmlException exception)
        {
            return (null, $"it is not XML that can be read ({exception.Message}).");
        }
    }

    private static XDocument Load(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true });
        return XDocument.Load(reader);
    }

    private sealed class UnknownForm(string message) : Exception(message);

    private sealed class Walk(ITableCatalog catalog, EnvironmentRuntime environment, Guid user, CancellationToken cancellationToken)
    {
        private int _parts;

        /// <summary>The activity table that a query about all activities is read for, else null.</summary>
        private TableInfo? _activity;

        public async ValueTask<RowPredicate> FetchAsync(XDocument document, TableInfo table)
        {
            // A comment or an instruction beside the root is nothing that Power Pages writes.
            if (document.Nodes().Count() != 1) throw new UnknownForm("it has something beside <fetch>.");
            var fetch = Named(document.Root!, "fetch");
            Attributes(fetch, "mapping");
            if (fetch.Attribute("mapping") is { Value: not "logical" }) throw new UnknownForm("its mapping is not 'logical'.");
            if (Children(fetch) is not [var entity]) throw new UnknownForm("<fetch> needs exactly one <entity>.");
            Attributes(Named(entity, "entity"), "name");
            // Activity tables share their privileges, so the portal writes one query for all of them, and each part says which kind it is about.
            if (table.IsActivity && Text(entity, "name") == Activities) _activity = table;
            else if (Text(entity, "name") != table.Name) throw new UnknownForm($"it is about '{Text(entity, "name")}' and not about '{table.Name}'.");

            var filters = new List<RowPredicate>();
            foreach (var child in Children(entity)) filters.Add(await FilterAsync(Named(child, "filter"), table));
            // Without any filter the portal gives every row. A filter without content never means that.
            return filters.Count == 0 ? Everything : AllOf(filters);
        }

        private async ValueTask<RowPredicate> FilterAsync(XElement filter, TableInfo table)
        {
            Attributes(filter, "type");
            var isOr = filter.Attribute("type")?.Value switch
            {
                null or "and" => false,
                "or" => true,
                var other => throw new UnknownForm($"the filter type '{other}' is not known."),
            };
            var parts = new List<RowPredicate>();
            foreach (var child in Children(filter))
            {
                parts.Add(child.Name.LocalName switch
                {
                    "filter" => await FilterAsync(Named(child, "filter"), table),
                    "condition" => Condition(Named(child, "condition"), table),
                    // Inside a filter only "any" was seen. "not any" would turn the meaning around.
                    _ => await LinkAsync(Named(child, "link-entity"), table, "any"),
                });
            }

            if (parts.Count == 0) throw new UnknownForm("it has an empty <filter>.");
            return isOr ? AnyOf(parts) : AllOf(parts);
        }

        private async ValueTask<RowPredicate> LinkAsync(XElement link, TableInfo parent, string type)
        {
            Count();
            Attributes(link, "name", "from", "to", "link-type", "visible", "intersect");
            if (Text(link, "link-type") != type) throw new UnknownForm($"a link-type is '{link.Attribute("link-type")?.Value}' where only '{type}' is known.");
            // FetchQuery accepts the same values of "intersect". Dataverse documents that it does not change the query.
            if (link.Attribute("visible") is { Value: not "false" } || link.Attribute("intersect") is { Value: not ("true" or "false") }) throw new UnknownForm("'visible' or 'intersect' has an unknown value.");
            var name = Text(link, "name");
            var table = await catalog.FindAsync(environment, name, cancellationToken) ?? throw new UnknownForm($"the table '{name}' does not exist.");
            var (from, to) = (IdColumn(table, Text(link, "from")), IdColumn(parent, Text(link, "to")));
            var children = Children(link);
            if (name == Mappings) return RowPredicate.Related(name, from, to, Own(children, parent, from, to));

            var parts = new List<RowPredicate>();
            foreach (var child in children)
            {
                parts.Add(child.Name.LocalName == "filter"
                    ? await FilterAsync(Named(child, "filter"), table)
                    // Below a link only "inner" was seen: the related row must have a related row.
                    : await LinkAsync(Named(child, "link-entity"), table, "inner"));
            }

            // A link without content asks that a related row exists, as FetchXML means it. It is how a parent with Global scope reads.
            return RowPredicate.Related(name, from, to, parts.Count == 0 ? Everything : AllOf(parts));
        }

        /// <summary>The link to the mapping of the caller, which is the only way a filter says who asks.</summary>
        private RowPredicate Own(List<XElement> children, TableInfo parent, string from, string to)
        {
            var isContact = parent.Name == "contact" && to == parent.PrimaryKey && from == "contact";
            var isAccount = parent.Name == "account" && to == parent.PrimaryKey && from == "parentcustomerid";
            if (!isContact && !isAccount) throw new UnknownForm($"a link to '{Mappings}' is neither that of a contact nor that of an account.");
            if (children is not [var filter] || filter.Name.LocalName != "filter" || Children(filter) is not [var condition])
                throw new UnknownForm($"a link to '{Mappings}' has more or less than the condition on its user.");
            Attributes(Named(filter, "filter"), "type");
            if (filter.Attribute("type") is { Value: not ("and" or "or") }) throw new UnknownForm("a filter type is not known.");
            Count();
            Attributes(Named(condition, "condition"), "attribute", "operator");
            if (Text(condition, "attribute") != "systemuser" || Text(condition, "operator") != "eq-userid" || Children(condition).Count > 0)
                throw new UnknownForm($"the condition on '{Mappings}' is not 'systemuser eq-userid'.");
            return Equal("systemuser", user);
        }

        private RowPredicate Condition(XElement condition, TableInfo table)
        {
            Count();
            Attributes(condition, "attribute", "operator", "value");
            // Who the mapping belongs to is only ever asked with eq-userid, in its link.
            if (table.Name == Mappings) throw new UnknownForm($"it has a condition on '{Mappings}' outside of its link.");
            var name = Text(condition, "attribute");
            if (table == _activity && name == "activitytypecode") return Kind(condition, table);
            if (!table.TryGetColumn(name, out var column) || column.Kind is ColumnKind.Other) throw new UnknownForm($"the table '{table.Name}' has no column '{name}' to compare.");
            var children = Children(condition);
            var value = condition.Attribute("value")?.Value;
            var @operator = Text(condition, "operator");
            if (@operator is "null" or "not-null")
            {
                if (value is not null || children.Count > 0) throw new UnknownForm($"'{@operator}' takes no value.");
                return @operator == "null" ? IsNull(name) : IsNotNull(name);
            }

            if (@operator == "in")
            {
                if (value is not null || children.Count is 0 or > QueryWriter.MostValues) throw new UnknownForm("'in' takes 1 to 900 values.");
                return In(name, [.. children.Select(child => Value(column, ValueOf(child)))]);
            }

            if (value is null || children.Count > 0) throw new UnknownForm($"'{@operator}' takes one value.");
            var comparison = @operator switch
            {
                "eq" => CompareOperator.Equal,
                "lt" => CompareOperator.LessThan,
                "le" => CompareOperator.LessOrEqual,
                "gt" => CompareOperator.GreaterThan,
                "ge" => CompareOperator.GreaterOrEqual,
                _ => throw new UnknownForm($"the operator '{@operator}' is not known."),
            };
            if (comparison is not CompareOperator.Equal && column.Kind is not (ColumnKind.Number or ColumnKind.Decimal)) throw new UnknownForm($"'{@operator}' is only known for numbers.");
            return new Compare(name, comparison, [Value(column, value)]);
        }

        /// <summary>Which activity a part of the shared query is about: the number of one table.</summary>
        private static RowPredicate Kind(XElement condition, TableInfo table) =>
            Text(condition, "operator") == "eq" && Children(condition).Count == 0
                && int.TryParse(condition.Attribute("value")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                ? code == table.TypeCode ? Everything : Nothing
                : throw new UnknownForm("the kind of an activity is not compared with 'eq' and a number.");

        private static string ValueOf(XElement element)
        {
            Attributes(Named(element, "value"));
            return element.HasElements || element.Nodes().Any(node => node is not XText) ? throw new UnknownForm("<value> holds only text.") : element.Value;
        }

        /// <summary>A value in the type of its column. Dates are not understood: what a date without a zone means depends on who asks.</summary>
        private static object Value(ColumnInfo column, string text) => column.Kind switch
        {
            ColumnKind.Text => text,
            ColumnKind.YesNo when text is "0" or "1" => text == "1",
            ColumnKind.Id or ColumnKind.Lookup when Guid.TryParse(text, out var id) => id,
            ColumnKind.Choice when int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var option) => option,
            ColumnKind.Number when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
            ColumnKind.Decimal when decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) => number,
            _ => throw new UnknownForm($"a value of the column '{column.Name}' cannot be understood."),
        };

        private static string IdColumn(TableInfo table, string name) =>
            table.TryGetColumn(name, out var column) && column.Kind is ColumnKind.Id or ColumnKind.Lookup
                ? name
                : throw new UnknownForm($"the table '{table.Name}' has no ID column '{name}'.");

        private void Count()
        {
            if (++_parts > QueryWriter.MostConditions) throw new UnknownForm($"it has more than {QueryWriter.MostConditions} conditions and links.");
        }

        private static XElement Named(XElement element, string name) =>
            element.Name.Namespace == XNamespace.None && element.Name.LocalName == name ? element : throw new UnknownForm($"<{element.Name.LocalName}> stands where <{name}> belongs.");

        private static List<XElement> Children(XElement element) =>
            [.. element.Nodes().Select(node => node as XElement is { } child && child.Name.Namespace == XNamespace.None ? child : throw new UnknownForm($"<{element.Name.LocalName}> holds something that is not an element."))];

        private static void Attributes(XElement element, params string[] allowed)
        {
            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name.Namespace != XNamespace.None || !allowed.Contains(attribute.Name.LocalName))
                    throw new UnknownForm($"the attribute '{attribute.Name.LocalName}' of <{element.Name.LocalName}> is not known.");
            }
        }

        private static string Text(XElement element, string attribute)
        {
            var text = element.Attribute(attribute)?.Value ?? throw new UnknownForm($"<{element.Name.LocalName}> lacks '{attribute}'.");
            return text.Length is > 0 and <= 128 ? text : throw new UnknownForm($"'{attribute}' of <{element.Name.LocalName}> has an unknown form.");
        }
    }
}
