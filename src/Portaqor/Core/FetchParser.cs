using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Portaqor;

/// <summary>Collects an interpolated string for <see cref="FetchQuery.Parse"/>. Not used directly.</summary>
[InterpolatedStringHandler]
public readonly struct FetchXml
{
    internal const char Open = '\uE000';
    internal const char Close = '\uE001';

    private readonly StringBuilder? _text;
    private readonly List<object?>? _values;

    /// <summary>Called by the compiler.</summary>
    public FetchXml(int literalLength, int formattedCount)
    {
        _text = new StringBuilder(literalLength + (formattedCount * 6));
        _values = new List<object?>(formattedCount);
    }

    internal string Text => _text?.ToString() ?? throw new ArgumentException("The query is empty.");

    internal IReadOnlyList<object?> Values => _values ?? [];

    /// <summary>Called by the compiler.</summary>
    public void AppendLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AsSpan().ContainsAny(Open, Close)) throw new FormatException("The query has a character that Portaqor uses itself.");
        _text!.Append(value);
    }

    /// <summary>Called by the compiler.</summary>
    public void AppendFormatted<T>(T value)
    {
        // The value stays outside the text until the XML is parsed. Escaping alone would still let it be a column name.
        _text!.Append(Open).Append(_values!.Count.ToString(CultureInfo.InvariantCulture)).Append(Close);
        _values.Add(value);
    }
}

/// <summary>Reads FetchXML against a fixed list of elements and attributes. Everything else is refused.</summary>
internal static class FetchParser
{
    private const int MaxLength = 65_536;

    public static FetchTable Parse(FetchXml xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml.Text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxLength,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
            });
            return new Walk(xml.Values).Fetch(XDocument.Load(reader).Root!);
        }
        catch (Exception exception) when (exception is XmlException or FormatException or ArgumentException)
        {
            throw new PortaqorException(ErrorCode.Invalid, $"The FetchXML was refused: {exception.Message}", exception);
        }
    }

    private sealed class Walk(IReadOnlyList<object?> values)
    {
        private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);

        public FetchTable Fetch(XElement fetch)
        {
            if (fetch.Name != "fetch") throw new FormatException("The first element must be <fetch>.");
            Attributes(fetch, "version", "mapping");
            var entities = Children(fetch, "entity").ToList();
            if (entities is not [var entity]) throw new FormatException("<fetch> needs exactly one <entity>.");
            Attributes(entity, "name");
            var root = Table(entity, FetchTable.Named(Column(entity, "name")));
            CheckAliases(root);
            return root;
        }

        private FetchTable Table(XElement element, FetchTable table)
        {
            var columns = ImmutableArray.CreateBuilder<string>();
            var orders = ImmutableArray.CreateBuilder<FetchOrder>();
            var filters = ImmutableArray.CreateBuilder<FetchFilter>();
            var links = ImmutableArray.CreateBuilder<FetchTable>();
            foreach (var child in Children(element, "attribute", "order", "filter", "link-entity"))
            {
                switch (child.Name.LocalName)
                {
                    case "attribute":
                        Leaf(child, "name");
                        if (Column(child, "name") is var column && !columns.Contains(column)) columns.Add(column);
                        break;
                    case "order":
                        Leaf(child, "attribute", "descending", "entityname");
                        orders.Add(new(Column(child, "attribute"), Flag(child, "descending"), Text(child, "entityname")));
                        break;
                    case "filter":
                        filters.Add(Filter(child));
                        break;
                    default:
                        links.Add(Link(child, insideFilter: false));
                        break;
                }
            }

            return table with { Columns = columns.ToImmutable(), Orders = orders.ToImmutable(), Filters = filters.ToImmutable(), Links = links.ToImmutable() };
        }

        private FetchTable Link(XElement element, bool insideFilter)
        {
            Attributes(element, "name", "from", "to", "alias", "link-type", "intersect", "visible");
            // Tools mark the table between two others with "intersect", and with "visible" whether an editor shows the link. Neither says anything
            // about the rows, so they go no further, and the link is checked and counted like any other.
            foreach (var mark in new[] { "intersect", "visible" })
            {
                if (Text(element, mark) is not (null or "true" or "false")) throw new FormatException($"The attribute '{mark}' of <link-entity> must be true or false.");
            }

            var join = Text(element, "link-type") switch
            {
                null or "inner" => FetchJoin.Inner,
                "outer" => FetchJoin.Outer,
                "any" => FetchJoin.Any,
                "not any" => FetchJoin.NotAny,
                var other => throw new FormatException($"The link-type '{other}' is not supported."),
            };
            if (insideFilter != (join is FetchJoin.Any or FetchJoin.NotAny)) throw new FormatException("A link-entity of type any or not any belongs inside a filter, every other one outside.");
            var alias = LinkAlias(element);
            var table = FetchTable.Named(Column(element, "name")) with { Join = join, From = Column(element, "from"), To = Column(element, "to"), Alias = alias };
            table = Table(element, table);
            if (insideFilter && table.Columns.Length + table.Orders.Length > 0) throw new FormatException("A join inside a filter returns no columns and has no order.");
            if (!insideFilter && table.Columns.Length > 0 && alias is null) throw new FormatException("A join that returns columns needs an alias.");
            return table;
        }

        private string? LinkAlias(XElement element)
        {
            var alias = Text(element, "alias");
            if (alias is null) return null;
            if (!IsAlias(alias)) throw new FormatException($"The alias '{alias}' must have 1 to 31 {Names.ColumnForm}, and must not start with 'pq_'.");
            if (!_aliases.Add(alias)) throw new FormatException($"The alias '{alias}' is used twice.");
            return alias;
        }

        private FetchFilter Filter(XElement element)
        {
            Attributes(element, "type");
            var isOr = Text(element, "type") switch
            {
                null or "and" => false,
                "or" => true,
                var other => throw new FormatException($"The filter type '{other}' is not known."),
            };
            var conditions = ImmutableArray.CreateBuilder<FetchCondition>();
            var filters = ImmutableArray.CreateBuilder<FetchFilter>();
            var links = ImmutableArray.CreateBuilder<FetchTable>();
            foreach (var child in Children(element, "condition", "filter", "link-entity"))
            {
                switch (child.Name.LocalName)
                {
                    case "condition":
                        conditions.Add(Condition(child));
                        break;
                    case "filter":
                        filters.Add(Filter(child));
                        break;
                    default:
                        links.Add(Link(child, insideFilter: true));
                        break;
                }
            }

            // Dataverse reads an empty filter as "every row".
            if (conditions.Count + filters.Count + links.Count == 0) throw new FormatException("A filter must not be empty.");
            return new FetchFilter(isOr, conditions.ToImmutable(), filters.ToImmutable(), links.ToImmutable());
        }

        private FetchCondition Condition(XElement element)
        {
            Attributes(element, "attribute", "operator", "value", "entityname");
            var name = Text(element, "operator") ?? throw new FormatException("A condition needs an operator.");
            if (!FetchForm.Operators.TryGetValue(name, out var count)) throw new FormatException($"The operator '{name}' is not supported.");
            var found = ImmutableArray.CreateBuilder<string>();
            if (element.Attribute("value") is { } single) found.Add(Insert(single.Value, name));
            foreach (var child in Children(element, "value"))
            {
                Attributes(child);
                if (child.HasElements) throw new FormatException("<value> holds only text.");
                found.Add(Insert(child.Value, name));
            }

            if (found.Count < count.Fewest || found.Count > count.Most) throw new FormatException($"The operator '{name}' does not take {found.Count} values.");
            return new FetchCondition(Column(element, "attribute"), name, found.ToImmutable(), Text(element, "entityname"));
        }

        /// <summary>Puts the values of the handler into the text. The result is never read as XML again.</summary>
        private string Insert(string text, string operatorName)
        {
            var result = new StringBuilder();
            var rest = text.AsSpan();
            while (rest.IndexOf(FetchXml.Open) is >= 0 and var start)
            {
                var end = rest.IndexOf(FetchXml.Close);
                var value = FetchForm.Text(values[int.Parse(rest[(start + 1)..end], CultureInfo.InvariantCulture)])
                    ?? throw new FormatException("A value of the query is null. Use the operator null, or leave the condition out.");
                result.Append(rest[..start]).Append(FetchForm.IsPattern(operatorName) ? FetchForm.EscapePattern(value) : value);
                rest = rest[(end + 1)..];
            }

            return result.Append(rest).ToString();
        }

        private void CheckAliases(FetchTable table)
        {
            foreach (var alias in table.Orders.Select(order => order.Alias).Concat(table.Filters.SelectMany(AliasesOf)))
            {
                if (alias is not null && !_aliases.Contains(alias)) throw new FormatException($"The entityname '{alias}' is not the alias of a join.");
            }

            foreach (var link in table.Links) CheckAliases(link);
        }

        private IEnumerable<string?> AliasesOf(FetchFilter filter)
        {
            foreach (var link in filter.Links) CheckAliases(link);
            return filter.Conditions.Select(condition => condition.Alias).Concat(filter.Filters.SelectMany(AliasesOf));
        }

        private static bool IsAlias(string alias) =>
            alias.Length <= 31 && Names.IsColumn(alias) && !alias.StartsWith("pq_", StringComparison.Ordinal);

        private static bool Flag(XElement element, string name) => Text(element, name) switch
        {
            null or "false" or "0" => false,
            "true" or "1" => true,
            var other => throw new FormatException($"'{other}' is not true or false."),
        };

        private static string Column(XElement element, string attribute)
        {
            var name = Text(element, attribute);
            return Names.IsColumn(name) ? name! : throw new FormatException($"<{element.Name}> needs '{attribute}' with a name of {Names.ColumnForm}.");
        }

        private static string? Text(XElement element, string attribute)
        {
            var text = element.Attribute(attribute)?.Value;
            return text is not null && text.AsSpan().ContainsAny(FetchXml.Open, FetchXml.Close)
                ? throw new FormatException($"A value of the handler is only allowed as the value of a condition, not in '{attribute}'.")
                : text;
        }

        private static void Leaf(XElement element, params string[] attributes)
        {
            Attributes(element, attributes);
            if (element.HasElements || element.Value.Length > 0) throw new FormatException($"<{element.Name}> must be empty.");
        }

        private static void Attributes(XElement element, params string[] allowed)
        {
            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name.Namespace != XNamespace.None || !allowed.Contains(attribute.Name.LocalName))
                    throw new FormatException($"The attribute '{attribute.Name.LocalName}' of <{element.Name.LocalName}> is not supported.");
            }
        }

        private static IEnumerable<XElement> Children(XElement element, params string[] allowed)
        {
            foreach (var node in element.Nodes())
            {
                if (node is not XElement child) throw new FormatException($"<{element.Name.LocalName}> must not contain text.");
                if (child.Name.Namespace != XNamespace.None || !allowed.Contains(child.Name.LocalName))
                    throw new FormatException($"<{child.Name.LocalName}> is not supported inside <{element.Name.LocalName}>.");
                yield return child;
            }
        }
    }
}
