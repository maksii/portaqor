using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>Which page of a query to read.</summary>
/// <param name="Size">Rows on a page.</param>
/// <param name="Number">Number of the page, from 1.</param>
/// <param name="Cookie">What Dataverse returned with the page before. Null when it returned none.</param>
internal readonly record struct QueryPage(int Size, int Number = 1, string? Cookie = null);

/// <summary>
/// Writes FetchXML. The query of the consumer and the filter of Portaqor are parts of one tree and are never joined as text. Every value and name is
/// escaped by the XML writer.
/// </summary>
internal static class QueryWriter
{
    /// <summary>Joins in one query, also those inside filters.</summary>
    public const int MostLinks = 15;

    /// <summary>Conditions and joins together.</summary>
    public const int MostConditions = 500;

    /// <summary>Values of one condition, so that the address stays below the limit of a batch.</summary>
    public const int MostValues = 900;

    /// <summary>Rows with which one query about a hierarchy starts. With the longest names 350 of them reach the length that a query may have.</summary>
    public const int MostRoots = 300;

    private static readonly XmlWriterSettings Settings = new()
    {
        OmitXmlDeclaration = true,
        // Otherwise a line break inside a value would change with the operating system.
        NewLineHandling = NewLineHandling.Entitize,
    };

    /// <summary>
    /// A query with the filter of the access beside the filters of the consumer, sorted by the consumer's columns and then by the primary key. Throws
    /// before anything is sent when it is larger than Dataverse accepts.
    /// </summary>
    /// <param name="query">The consumer's query, or one of Portaqor.</param>
    /// <param name="primaryKey">Primary key of the main table.</param>
    /// <param name="where">Which rows are allowed. <see cref="RowPredicate.Nothing"/> throws: it never reaches Dataverse.</param>
    /// <param name="page">Which page.</param>
    /// <param name="withValues">False for logs: every value is a question mark.</param>
    public static string Write(FetchTable query, string primaryKey, RowPredicate where, QueryPage page, bool withValues = true)
    {
        var text = new StringBuilder(512);
        using (var writer = XmlWriter.Create(text, Settings))
        {
            var walk = new Walk(writer, withValues);
            StartFetch(writer, page, withValues);
            walk.Table("entity", query.Columns.Contains(primaryKey) ? query : query with { Columns = query.Columns.Add(primaryKey) }, where);
            if (!query.Orders.Any(order => order.Alias is null && order.Column == primaryKey)) walk.Order(new FetchOrder(primaryKey, false));
            writer.WriteEndElement();
            writer.WriteEndElement();
            walk.Check(query.Name);
        }

        return text.ToString();
    }

    /// <summary>
    /// Whether a row exists: at most one row with its ID under the name <paramref name="mark"/>, which tells the questions of one batch apart.
    /// </summary>
    public static string WriteQuestion(string table, string primaryKey, RowPredicate where, string mark)
    {
        if (where is RowPredicate.EveryRow) throw new InvalidOperationException($"A question about '{table}' without a condition is a mistake.");
        var text = new StringBuilder(512);
        using (var writer = XmlWriter.Create(text, Settings))
        {
            var walk = new Walk(writer, true);
            StartFetch(writer, new QueryPage(1), true);
            writer.WriteStartElement("entity");
            writer.WriteAttributeString("name", table);
            Element(writer, "attribute", ("name", primaryKey), ("alias", mark));
            walk.Filter(where);
            writer.WriteEndElement();
            writer.WriteEndElement();
            walk.Check(table);
        }

        return text.ToString();
    }

    /// <summary>
    /// The IDs of some rows and of all rows below them. A hierarchy never stands beside anything else: next to a join in a filter Dataverse silently
    /// returns too few rows.
    /// </summary>
    public static string WriteHierarchy(string table, string primaryKey, IReadOnlyCollection<Guid> roots, QueryPage page)
    {
        if (roots.Count is 0 or > MostRoots) throw new ArgumentException($"A hierarchy starts with 1 to {MostRoots} rows, not {roots.Count}.", nameof(roots));
        var text = new StringBuilder(512);
        using (var writer = XmlWriter.Create(text, Settings))
        {
            StartFetch(writer, page, true);
            writer.WriteStartElement("entity");
            writer.WriteAttributeString("name", table);
            Element(writer, "attribute", ("name", primaryKey));
            writer.WriteStartElement("filter");
            writer.WriteAttributeString("type", "or");
            foreach (var root in roots) Element(writer, "condition", ("attribute", primaryKey), ("operator", "eq-or-under"), ("value", root.ToString("D")));
            writer.WriteEndElement();
            Element(writer, "order", ("attribute", primaryKey));
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        return text.ToString();
    }

    private static void StartFetch(XmlWriter writer, QueryPage page, bool withValues)
    {
        writer.WriteStartElement("fetch");
        writer.WriteAttributeString("count", page.Size.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("page", page.Number.ToString(CultureInfo.InvariantCulture));
        if (page.Cookie is not null && withValues) writer.WriteAttributeString("paging-cookie", page.Cookie);
    }

    private static void Element(XmlWriter writer, string name, params ReadOnlySpan<(string Name, string? Value)> attributes)
    {
        writer.WriteStartElement(name);
        foreach (var (attribute, value) in attributes)
        {
            if (value is not null) writer.WriteAttributeString(attribute, value);
        }

        writer.WriteEndElement();
    }

    private sealed class Walk(XmlWriter writer, bool withValues)
    {
        private int _links;
        private int _conditions;

        public void Check(string table)
        {
            if (_links > MostLinks) throw TooLarge($"{_links} joins, and Dataverse accepts {MostLinks}");
            if (_links + _conditions > MostConditions) throw TooLarge($"{_links + _conditions} conditions and joins, and Dataverse accepts {MostConditions}");

            PortaqorException TooLarge(string what) => new(ErrorCode.Failed, $"The query for '{table}' with its permission filter has {what}. Nothing was sent.");
        }

        /// <summary>Leaves the element open.</summary>
        public void Table(string element, FetchTable table, RowPredicate where)
        {
            writer.WriteStartElement(element);
            writer.WriteAttributeString("name", table.Name);
            if (table.Join is not FetchJoin.None)
            {
                _links++;
                writer.WriteAttributeString("from", table.From);
                writer.WriteAttributeString("to", table.To);
                if (table.Alias is not null) writer.WriteAttributeString("alias", table.Alias);
                writer.WriteAttributeString("link-type", table.Join switch
                {
                    FetchJoin.Inner => "inner",
                    FetchJoin.Outer => "outer",
                    FetchJoin.Any => "any",
                    FetchJoin.NotAny => "not any",
                    _ => throw new InvalidOperationException($"{table.Join} is no join."),
                });
            }

            foreach (var column in table.Columns) Element(writer, "attribute", ("name", column));
            Filters(table.Filters, where);
            foreach (var link in table.Links)
            {
                Table("link-entity", link, RowPredicate.Everything);
                writer.WriteEndElement();
            }

            foreach (var order in table.Orders) Order(order);
        }

        public void Order(FetchOrder order) =>
            Element(writer, "order", ("attribute", order.Column), ("descending", order.Descending ? "true" : null), ("entityname", order.Alias));

        /// <summary>
        /// Each filter keeps its own element below one "and", so an "or" of the consumer can never include the permission. No restriction means no
        /// filter, because an empty one would be read as "every row" also in other places.
        /// </summary>
        private void Filters(ImmutableArray<FetchFilter> filters, RowPredicate where)
        {
            var isFree = where is RowPredicate.EveryRow;
            var count = filters.Length + (isFree ? 0 : 1);
            if (count == 0) return;
            if (count > 1) StartFilter(isOr: false);
            foreach (var filter in filters) Filter(filter);
            if (!isFree) Filter(where);
            if (count > 1) writer.WriteEndElement();
        }

        private void StartFilter(bool isOr)
        {
            writer.WriteStartElement("filter");
            writer.WriteAttributeString("type", isOr ? "or" : "and");
        }

        // The consumer's part ------------------------------------------------------------------------------------------------

        private void Filter(FetchFilter filter)
        {
            if (filter.Conditions.Length + filter.Filters.Length + filter.Links.Length == 0) throw new InvalidOperationException("An empty filter allows every row.");
            StartFilter(filter.IsOr);
            foreach (var condition in filter.Conditions) Condition(condition);
            foreach (var inner in filter.Filters) Filter(inner);
            foreach (var link in filter.Links)
            {
                Table("link-entity", link, RowPredicate.Everything);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        private void Condition(FetchCondition condition)
        {
            StartCondition(condition.Column, condition.Operator, condition.Alias);
            if (FetchForm.Operators[condition.Operator].Most > 1) Values(condition.Column, condition.Values);
            else if (condition.Values is [var value]) writer.WriteAttributeString("value", withValues ? value : "?");
            writer.WriteEndElement();
        }

        // Portaqor's part ---------------------------------------------------------------------------------------------------

        public void Filter(RowPredicate predicate)
        {
            StartFilter(predicate is RowPredicate.Or);
            switch (predicate)
            {
                case RowPredicate.And all:
                    foreach (var item in all.Items) Part(item);
                    break;
                case RowPredicate.Or any:
                    foreach (var item in any.Items) Part(item);
                    break;
                default:
                    Part(predicate);
                    break;
            }

            writer.WriteEndElement();
        }

        private void Part(RowPredicate predicate)
        {
            switch (predicate)
            {
                case RowPredicate.Compare compare:
                    Condition(compare);
                    break;
                case RowPredicate.Exists exists:
                    Exists(exists);
                    break;
                case RowPredicate.And or RowPredicate.Or:
                    Filter(predicate);
                    break;
                default:
                    // "Nothing" is answered without a query, and "everything" has no filter.
                    throw new InvalidOperationException($"{predicate.GetType().Name} cannot be a part of a query.");
            }
        }

        private void Condition(RowPredicate.Compare compare)
        {
            StartCondition(compare.Column, compare.Operator switch
            {
                CompareOperator.Equal => "eq",
                CompareOperator.In => "in",
                CompareOperator.IsNull => "null",
                CompareOperator.IsNotNull => "not-null",
                CompareOperator.LessThan => "lt",
                CompareOperator.LessOrEqual => "le",
                CompareOperator.GreaterThan => "gt",
                CompareOperator.GreaterOrEqual => "ge",
                _ => throw new InvalidOperationException($"{compare.Operator} is no comparison."),
            }, null);
            if (compare.Operator is CompareOperator.In) Values(compare.Column, compare.Values.Select(value => FetchForm.Text(value)!));
            else if (compare.Values is [var value]) writer.WriteAttributeString("value", withValues ? FetchForm.Text(value) : "?");
            writer.WriteEndElement();
        }

        /// <summary>The link type "any" finds each row once, also inside an "or".</summary>
        private void Exists(RowPredicate.Exists exists)
        {
            if (exists.Through is not { } through)
            {
                StartAny(exists.Table, exists.From, exists.To, exists.Where);
                return;
            }

            // The hidden table has the ID of the related row already. When nothing else of that row matters, one join is enough.
            if (Renamed(exists.Where, exists.From, through.To) is { } known)
            {
                StartAny(through.Table, through.From, exists.To, known);
                return;
            }

            _links++;
            Any(through.Table, through.From, exists.To);
            StartFilter(isOr: false);
            StartAny(exists.Table, exists.From, through.To, exists.Where);
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        private void StartAny(string table, string from, string to, RowPredicate where)
        {
            _links++;
            Any(table, from, to);
            if (where is not RowPredicate.EveryRow) Filter(where);
            writer.WriteEndElement();
        }

        private void Any(string table, string from, string to)
        {
            writer.WriteStartElement("link-entity");
            writer.WriteAttributeString("name", table);
            writer.WriteAttributeString("from", from);
            writer.WriteAttributeString("to", to);
            writer.WriteAttributeString("link-type", "any");
        }

        /// <summary>The predicate with another name for one column, or null when it looks at any other column.</summary>
        private static RowPredicate? Renamed(RowPredicate predicate, string column, string name)
        {
            switch (predicate)
            {
                case RowPredicate.EveryRow:
                    return predicate;
                case RowPredicate.Compare compare when compare.Column == column:
                    return new RowPredicate.Compare(name, compare.Operator, compare.Values);
                case RowPredicate.Exists exists when exists.To == column:
                    return RowPredicate.Related(exists.Table, exists.From, name, exists.Where, exists.Through);
                case RowPredicate.And all when All(all.Items) is { } items:
                    return RowPredicate.AllOf(items);
                case RowPredicate.Or any when All(any.Items) is { } items:
                    return RowPredicate.AnyOf(items);
                default:
                    return null;
            }

            List<RowPredicate>? All(IReadOnlyList<RowPredicate> items)
            {
                var renamed = items.Select(item => Renamed(item, column, name)).OfType<RowPredicate>().ToList();
                return renamed.Count == items.Count ? renamed : null;
            }
        }

        // Both --------------------------------------------------------------------------------------------------------------

        private void StartCondition(string column, string name, string? alias)
        {
            _conditions++;
            writer.WriteStartElement("condition");
            if (alias is not null) writer.WriteAttributeString("entityname", alias);
            writer.WriteAttributeString("attribute", column);
            writer.WriteAttributeString("operator", name);
        }

        private void Values(string column, IEnumerable<string> values)
        {
            var count = 0;
            foreach (var value in values)
            {
                if (++count > MostValues) throw new PortaqorException(ErrorCode.Failed, $"The condition on '{column}' has more than {MostValues} values. Nothing was sent.");
                if (withValues || count == 1) writer.WriteElementString("value", withValues ? value : "?");
            }

            // Dataverse refuses some empty lists and ignores others.
            if (count == 0) throw new InvalidOperationException($"The condition on '{column}' has no value.");
        }
    }
}
