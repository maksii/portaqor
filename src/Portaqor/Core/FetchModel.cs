using System.Collections.Immutable;
using System.Globalization;
using System.Xml;

namespace Portaqor;

/// <summary>How a joined table takes part in the query.</summary>
internal enum FetchJoin
{
    /// <summary>The main table.</summary>
    None,
    Inner,
    Outer,

    /// <summary>Inside a filter: at least one related row matches.</summary>
    Any,

    /// <summary>Inside a filter: no related row matches.</summary>
    NotAny,
}

/// <summary>The main table or a joined one. <see cref="From"/> is a column of this table, <see cref="To"/> one of the table around it.</summary>
internal sealed record FetchTable(
    string Name,
    FetchJoin Join,
    string? From,
    string? To,
    string? Alias,
    ImmutableArray<string> Columns,
    ImmutableArray<FetchOrder> Orders,
    ImmutableArray<FetchFilter> Filters,
    ImmutableArray<FetchTable> Links)
{
    public static FetchTable Named(string name) => new(name, FetchJoin.None, null, null, null, [], [], [], []);
}

/// <summary>Conditions, groups and "any" joins that are combined with "or" when <see cref="IsOr"/>, else with "and". Never empty.</summary>
internal sealed record FetchFilter(
    bool IsOr, ImmutableArray<FetchCondition> Conditions, ImmutableArray<FetchFilter> Filters, ImmutableArray<FetchTable> Links)
{
    public FetchFilter(bool isOr, ImmutableArray<FetchCondition> conditions) : this(isOr, conditions, [], []) { }
}

/// <summary>A condition. The values are final text without XML escaping.</summary>
/// <param name="Column">Column of the table around it, or of the join named by <paramref name="Alias"/>.</param>
/// <param name="Operator">FetchXML operator from <see cref="FetchForm.Operators"/>.</param>
/// <param name="Values">As many as the operator takes.</param>
/// <param name="Alias">The <c>entityname</c> of FetchXML.</param>
internal sealed record FetchCondition(string Column, string Operator, ImmutableArray<string> Values, string? Alias = null);

/// <summary>A sort column.</summary>
internal sealed record FetchOrder(string Column, bool Descending, string? Alias = null);

/// <summary>Names, operators and value texts of FetchXML.</summary>
internal static class FetchForm
{
    /// <summary>
    /// Allowed operators and the number of values. None of them depends on a user, a business unit or a hierarchy: they would mean
    /// the application user.
    /// </summary>
    public static IReadOnlyDictionary<string, (int Fewest, int Most)> Operators { get; } = BuildOperators();

    public static bool IsPattern(string name) =>
        name is "like" or "not-like" or "begins-with" or "not-begin-with" or "ends-with" or "not-end-with";

    /// <summary>In a pattern the three special characters of a value stand for themselves.</summary>
    public static string EscapePattern(string value) =>
        value.Replace("[", "[[]", StringComparison.Ordinal).Replace("%", "[%]", StringComparison.Ordinal).Replace("_", "[_]", StringComparison.Ordinal);

    public static string Column(string name, string what) =>
        Names.IsColumn(name) ? name : throw new ArgumentException($"'{name}' is not a {what} name. Use {Names.ColumnForm}.", nameof(name));

    /// <summary>The text of a value, or null for null. A character that XML cannot hold is refused as invalid input.</summary>
    public static string? Text(object? value)
    {
        var text = value switch
        {
            null => null,
            string content => content,
            bool flag => flag ? "1" : "0",
            Guid id => id.ToString("D"),
            RowReference reference => reference.Id.ToString("D"),
            DateTimeOffset time => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateTime { Kind: DateTimeKind.Utc } time => time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Enum choice => choice.ToString("D"),
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal or double or float =>
                ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            _ => throw new ArgumentException($"A {value.GetType().Name} cannot be compared in a query. Use text, a number, true or false, a Guid, a RowReference, a DateTimeOffset, a UTC DateTime, a DateOnly or a choice."),
        };
        try
        {
            return text is null ? null : XmlConvert.VerifyXmlChars(text);
        }
        catch (XmlException exception)
        {
            throw new PortaqorException(ErrorCode.Invalid, "A value in a query has a character that XML does not allow.", exception);
        }
    }

    private static Dictionary<string, (int, int)> BuildOperators()
    {
        var all = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        Add(0, 0, "null", "not-null", "today", "yesterday", "tomorrow", "last-seven-days", "next-seven-days",
            "last-week", "this-week", "next-week", "last-month", "this-month", "next-month", "last-year", "this-year", "next-year");
        Add(1, 1, "eq", "ne", "gt", "ge", "lt", "le", "like", "not-like", "begins-with", "not-begin-with", "ends-with", "not-end-with",
            "on", "on-or-before", "on-or-after");
        foreach (var unit in (string[])["hours", "days", "weeks", "months", "years"]) Add(1, 1, $"last-x-{unit}", $"next-x-{unit}", $"olderthan-x-{unit}");
        Add(1, 1, "olderthan-x-minutes");
        Add(2, 2, "between", "not-between");
        Add(1, int.MaxValue, "in", "not-in", "contain-values", "not-contain-values");
        return all;

        void Add(int fewest, int most, params string[] names)
        {
            foreach (var name in names) all.Add(name, (fewest, most));
        }
    }
}
