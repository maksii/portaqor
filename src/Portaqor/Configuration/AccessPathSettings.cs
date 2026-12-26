using System.Globalization;
using System.Text.RegularExpressions;

namespace Portaqor.Configuration;

/// <summary>An access path as configured. Threshold checks it against the metadata of every environment that uses it.</summary>
/// <remarks>
/// <c>Path</c>: Key path, for messages.<br/>
/// <c>Target</c>: Table of the records.<br/>
/// <c>Steps</c>: From the contact to the target, never empty. The last one reaches <paramref name="Target"/>.<br/>
/// <c>Allows</c>: What the path grants.
/// </remarks>
internal sealed record AccessPathSettings(string Name, string Path, string Target, IReadOnlyList<PathStep> Steps, Privilege Allows);

/// <summary>One join.</summary>
/// <param name="To">Table that this step reaches.</param>
/// <param name="Via">
/// Lookup column on either of the two tables, or schema name of a many-to-many relationship. Which one it is follows from the
/// metadata.
/// </param>
/// <param name="Where">Conditions on the reached table. All must hold.</param>
/// <param name="IncludeDescendants">Also the rows below the reached one in the table's hierarchy.</param>
internal sealed record PathStep(string To, string Via, IReadOnlyList<PathCondition> Where, bool IncludeDescendants);

/// <summary>Comparisons of one column, combined with "or".</summary>
internal sealed record PathCondition(string Column, IReadOnlyList<PathComparison> Alternatives)
{
    /// <summary>Text for explanations.</summary>
    public override string ToString() => string.Join(" or ", Alternatives.Select(alternative => $"{Column} {alternative}"));
}

internal enum PathOperator
{
    Equal,
    In,
    IsNull,
    IsNotNull,
    LessThan,
    LessOrEqual,
    GreaterThan,
    GreaterOrEqual,
}

/// <summary>One comparison.</summary>
/// <remarks><c>Values</c>: <see cref="string"/>, <see cref="decimal"/>, <see cref="bool"/>, <see cref="Guid"/>, <see
/// cref="DateTimeOffset"/> or <see cref="PathNow"/>. They are converted to the type of the column when the metadata is
/// known.</remarks>
internal sealed record PathComparison(PathOperator Operator, IReadOnlyList<object> Values)
{
    public override string ToString() => Operator switch
    {
        PathOperator.Equal => $"= {Values[0]}",
        PathOperator.In => $"in [{string.Join(", ", Values)}]",
        PathOperator.IsNull => "is null",
        PathOperator.IsNotNull => "is not null",
        PathOperator.LessThan => $"< {Values[0]}",
        PathOperator.LessOrEqual => $"<= {Values[0]}",
        PathOperator.GreaterThan => $"> {Values[0]}",
        _ => $">= {Values[0]}",
    };
}

/// <summary>The time of the decision, in UTC.</summary>
internal sealed record PathNow
{
    public override string ToString() => "now";
}

/// <summary>
/// Reads conditions such as <c>smp_until is null or smp_until &gt; now</c>. There is no "not equal" and no "not in", because
/// Dataverse does not document how they treat empty columns.
/// </summary>
internal static partial class PathConditionParser
{
    /// <summary>Throws <see cref="FormatException"/> with a text for the operator.</summary>
    public static PathCondition Parse(string text)
    {
        if (!string.IsNullOrWhiteSpace(Token().Replace(text, ""))) throw new FormatException("has a character that is not understood.");
        var rest = new Queue<string>(Token().Matches(text).Select(token => token.Value));
        string? column = null;
        var alternatives = new List<PathComparison>();
        do
        {
            var name = Next(rest);
            if (!Names.IsColumn(name)) throw new FormatException($"must start with a column, not '{name}'.");
            if (column is not null && column != name) throw new FormatException("may combine only comparisons of one column with 'or'. Use a condition for each column.");
            column = name;
            alternatives.Add(Comparison(rest));
        }
        while (rest.TryDequeue(out var word) && (word == "or" ? true : throw new FormatException($"has an unexpected '{word}'.")));

        return new PathCondition(column, alternatives);
    }

    private static PathComparison Comparison(Queue<string> rest)
    {
        switch (Next(rest))
        {
            case "=": return new(PathOperator.Equal, [Value(rest)]);
            case "<": return new(PathOperator.LessThan, [Ordered(rest)]);
            case "<=": return new(PathOperator.LessOrEqual, [Ordered(rest)]);
            case ">": return new(PathOperator.GreaterThan, [Ordered(rest)]);
            case ">=": return new(PathOperator.GreaterOrEqual, [Ordered(rest)]);
            case "is" when Next(rest) is var word:
                if (word == "null") return new(PathOperator.IsNull, []);
                if (word == "not" && Next(rest) == "null") return new(PathOperator.IsNotNull, []);
                throw new FormatException("needs 'null' or 'not null' after 'is'.");
            case "in":
                Expect(rest, "[");
                var values = new List<object> { Value(rest) };
                while (rest.TryPeek(out var next) && next == ",")
                {
                    rest.Dequeue();
                    values.Add(Value(rest));
                }

                Expect(rest, "]");
                return new(PathOperator.In, values);
            case var other: throw new FormatException($"has the unknown comparison '{other}'. Use =, <, <=, >, >=, in, is null or is not null.");
        }
    }

    private static object Ordered(Queue<string> rest) =>
        Value(rest) is var value && value is decimal or DateTimeOffset or PathNow ? value : throw new FormatException("can order only numbers and times.");

    private static object Value(Queue<string> rest)
    {
        var word = Next(rest);
        if (word == "now") return new PathNow();
        if (word is "true" or "false") return word == "true";
        if (word[0] == '\'') return word[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (Guid.TryParseExact(word, "D", out var id)) return id;
        if (decimal.TryParse(word, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return number;
        if (DateTimeOffset.TryParseExact(word, ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss'Z'"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)) return time;
        throw new FormatException($"has the value '{word}'. Use a number (for a choice its number), a GUID, 'text' in quotes, true, false, a UTC time or now.");
    }

    private static void Expect(Queue<string> rest, string expected)
    {
        if (Next(rest) is var word && word != expected) throw new FormatException($"needs '{expected}', not '{word}'.");
    }

    private static string Next(Queue<string> rest) => rest.TryDequeue(out var word) ? word : throw new FormatException("ends too early.");

    [GeneratedRegex(@"'(?:[^']|'')*'|<=|>=|[=<>,\[\]]|[A-Za-z0-9_.:+-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
