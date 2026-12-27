using System.Collections;
using System.Collections.Immutable;

namespace Portaqor;

/// <summary>A Dataverse query. It cannot be changed; each method returns a new one.</summary>
public sealed class FetchQuery
{
    private FetchQuery(FetchTable root, bool matchesNothing = false)
    {
        Root = root;
        MatchesNothing = matchesNothing;
    }

    internal FetchTable Root { get; }

    /// <summary>
    /// A condition such as "one of" with an empty list can never be true. The query is then not sent, because Dataverse reads an
    /// empty condition as no condition.
    /// </summary>
    internal bool MatchesNothing { get; }

    /// <summary>Starts a simple query. Joins and groups of conditions need <see cref="Parse"/>.</summary>
    public static FetchQuery From(string table) => new(FetchTable.Named(FetchForm.Column(table, "table")));

    /// <summary>
    /// Reads FetchXML written as an interpolated string: <c>FetchQuery.Parse($"&lt;fetch&gt;…{value}…&lt;/fetch&gt;")</c>. Each
    /// <c>{value}</c> becomes text inside the XML and can never add a condition. A plain string does not compile, for the same
    /// reason. For XML with braces of its own, start the string with <c>$$"""</c>.
    /// </summary>
    /// <remarks>
    /// Values are accepted only as the value of a condition, and <c>%</c>, <c>_</c> and <c>[</c> in them have no special meaning.
    /// Totals, <c>distinct</c>, <c>top</c>, paging and <c>all-attributes</c> are refused.
    /// </remarks>
    public static FetchQuery Parse(FetchXml xml) => new(FetchParser.Parse(xml));

    /// <summary>
    /// Columns to return. Without a selection, those that the result type names. For <see cref="Row"/> the default is the ID and any version.
    /// </summary>
    public FetchQuery Select(params string[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var added = columns.Select(column => FetchForm.Column(column, "column"));
        return With(Root with { Columns = [.. Root.Columns.Union(added, StringComparer.Ordinal)] });
    }

    /// <summary>Adds a condition. All conditions must be true.</summary>
    /// <param name="column">Logical name of the column.</param>
    /// <param name="comparison">How to compare.</param>
    /// <param name="values">No value, one value, or any number for <see cref="Comparison.In"/>. A collection counts as its elements.</param>
    public FetchQuery Where(string column, Comparison comparison, params object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        FetchForm.Column(column, "column");
        var flat = values.SelectMany(Elements).ToList();
        var (fewest, most) = comparison switch
        {
            Comparison.IsEmpty or Comparison.IsNotEmpty => (0, 0),
            Comparison.In => (0, int.MaxValue),
            _ => (1, 1),
        };
        if (flat.Count < fewest || flat.Count > most) throw new ArgumentException($"{comparison} does not take {flat.Count} values.", nameof(values));
        if (comparison is Comparison.In && flat.Count == 0) return new FetchQuery(Root, matchesNothing: true);

        var texts = flat.Select(value => FetchForm.Text(value) ?? throw new ArgumentException($"Compare with {nameof(Comparison.IsEmpty)} instead of null.", nameof(values))).ToImmutableArray();
        var filter = comparison switch
        {
            Comparison.Equal => One("eq"),
            // Dataverse leaves out empty columns. The documented meaning here includes them.
            Comparison.NotEqual => new FetchFilter(true, [new(column, "ne", texts), new(column, "null", [])]),
            Comparison.GreaterThan => One("gt"),
            Comparison.GreaterOrEqual => One("ge"),
            Comparison.LessThan => One("lt"),
            Comparison.LessOrEqual => One("le"),
            Comparison.In => One("in"),
            Comparison.Contains => Like($"%{FetchForm.EscapePattern(texts[0])}%"),
            Comparison.StartsWith => Like($"{FetchForm.EscapePattern(texts[0])}%"),
            Comparison.IsEmpty => One("null"),
            Comparison.IsNotEmpty => One("not-null"),
            _ => throw new ArgumentOutOfRangeException(nameof(comparison)),
        };
        return With(Root with { Filters = Root.Filters.Add(filter) });

        FetchFilter One(string name) => new(false, [new(column, name, texts)]);
        FetchFilter Like(string pattern) => new(false, [new(column, "like", [pattern])]);
    }

    /// <summary>Adds a sort column. Portaqor adds the ID as the last one, so that paging is stable.</summary>
    public FetchQuery OrderBy(string column, bool descending = false) =>
        With(Root with { Orders = Root.Orders.Add(new(FetchForm.Column(column, "column"), descending)) });

    /// <summary>Infer a selection only when the handler named no columns. The usual declaration checks apply to the result.</summary>
    internal FetchQuery ForResult<T>() where T : class
    {
        if (typeof(T) == typeof(Row) || HasSelection(Root)) return this;
        var columns = RowMapper<T>.Columns.Where(column => column.Column is not null).ToLookup(column => column.Alias, column => column.Column!);
        foreach (var group in columns)
            if (group.Key is { } alias && !HasAlias(Root, alias)) throw new InvalidOperationException($"No joined table has the alias '{alias}'.");
        return With(SelectColumns(Root));

        static bool HasSelection(FetchTable table) => !table.Columns.IsEmpty || table.Links.Any(HasSelection);

        static bool HasAlias(FetchTable table, string alias) => table.Links.Any(link => link.Alias == alias || HasAlias(link, alias));

        FetchTable SelectColumns(FetchTable table) => table with
        {
            Columns = table.Join is not FetchJoin.None && table.Alias is null ? [] : [.. columns[table.Alias].Distinct(StringComparer.Ordinal)],
            Links = [.. table.Links.Select(SelectColumns)],
        };
    }

    private FetchQuery With(FetchTable root) => new(root, MatchesNothing);

    private static IEnumerable<object?> Elements(object? value) =>
        value is IEnumerable list and not string ? list.Cast<object?>() : [value];
}

/// <summary>Comparisons in a query.</summary>
public enum Comparison
{
    /// <summary>Equal.</summary>
    Equal,

    /// <summary>Not equal. Also true for an empty column.</summary>
    NotEqual,

    /// <summary>Greater.</summary>
    GreaterThan,

    /// <summary>Greater or equal.</summary>
    GreaterOrEqual,

    /// <summary>Less.</summary>
    LessThan,

    /// <summary>Less or equal.</summary>
    LessOrEqual,

    /// <summary>One of several values.</summary>
    In,

    /// <summary>Contains this text. Wildcards in it have no meaning.</summary>
    Contains,

    /// <summary>Starts with this text. Wildcards in it have no meaning.</summary>
    StartsWith,

    /// <summary>Empty.</summary>
    IsEmpty,

    /// <summary>Not empty.</summary>
    IsNotEmpty,
}
