using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Portaqor.Testing;

/// <summary>Conversion and comparison of column values. Stored types: string, int, long, decimal, double, bool, Guid,
/// <see cref="Reference"/>, UTC <see cref="DateTime"/>, <see cref="DateOnly"/> and int[].</summary>
internal static class Values
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>From a value that a test wrote in C#.</summary>
    public static object? FromClr(ColumnModel column, object? value)
    {
        if (value is null) return null;
        return column.Type switch
        {
            ColumnType.Text or ColumnType.Memo => Convert.ToString(value, Invariant),
            ColumnType.Integer or ColumnType.Choice or ColumnType.State or ColumnType.Status => Convert.ToInt32(value, Invariant),
            ColumnType.BigInt => Convert.ToInt64(value, Invariant),
            ColumnType.Decimal => Round(column, Convert.ToDecimal(value, Invariant)),
            ColumnType.Double => Convert.ToDouble(value, Invariant),
            ColumnType.Boolean => Convert.ToBoolean(value, Invariant),
            ColumnType.DateTime => value switch
            {
                DateTimeOffset offset => Seconds(offset.UtcDateTime),
                DateTime time => Seconds(time.ToUniversalTime()),
                _ => ParseDate(Convert.ToString(value, Invariant)!) ?? throw new ArgumentException($"'{value}' is no date for {column.Name}."),
            },
            ColumnType.DateOnly => value is DateOnly date ? date : DateOnly.Parse(Convert.ToString(value, Invariant)!, Invariant),
            ColumnType.Choices => value is int[] many ? many : ((IEnumerable)value).Cast<int>().ToArray(),
            ColumnType.Guid => value is Guid id ? id : Guid.Parse(Convert.ToString(value, Invariant)!),
            ColumnType.Lookup => value switch
            {
                Reference reference => reference,
                Guid id when column.Targets.Count == 1 => new Reference(column.Targets[0], id),
                _ => throw new ArgumentException($"{column.Name} needs a Reference, because it can point to: {string.Join(", ", column.Targets)}."),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };
    }

    /// <summary>From a request body. Errors are those of the Web API.</summary>
    public static object? FromJson(TableModel table, ColumnModel column, JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonValue value) throw Cannot(node.ToJsonString(), column);
        var kind = value.GetValueKind();
        var text = kind == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        switch (column.Type)
        {
            case ColumnType.Text or ColumnType.Memo:
                if (kind != JsonValueKind.String) throw Cannot(text, column);
                if (text.Length > column.MaxLength)
                    throw new DataverseError(400, "0x80044331", $"A validation error occurred.  The length of the '{column.Name}' attribute of the " +
                        $"'{table.Name}' entity exceeded the maximum allowed length of '{column.MaxLength}'.");
                return text.Length == 0 ? null : text;
            case ColumnType.Integer or ColumnType.Choice or ColumnType.State or ColumnType.Status:
                if (!int.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var number)) throw Cannot(text, column);
                if (column.Type == ColumnType.Choice && !column.Labels.ContainsKey(number))
                    throw new DataverseError(400, "0x8004431a", $"A validation error occurred. The value {number} of '{column.Name}' on record of type " +
                        $"'{table.Name}' is outside the valid range. Accepted Values: {string.Join(",", column.Labels.Keys)}");
                return number;
            case ColumnType.BigInt:
                return long.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var large) ? large : throw Cannot(text, column);
            case ColumnType.Decimal:
                return decimal.TryParse(text, NumberStyles.Float, Invariant, out var exact) ? Round(column, exact) : throw Cannot(text, column);
            case ColumnType.Double:
                return double.TryParse(text, NumberStyles.Float, Invariant, out var floating) ? floating : throw Cannot(text, column);
            case ColumnType.Boolean:
                return kind is JsonValueKind.True or JsonValueKind.False ? kind == JsonValueKind.True : throw Cannot(text, column);
            case ColumnType.DateTime:
                return ParseDate(text) ?? throw NoDate();
            case ColumnType.DateOnly:
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date) ? date : throw Cannot(text, column);
            case ColumnType.Choices:
                return text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(part =>
                    int.TryParse(part, NumberStyles.None, Invariant, out var choice) && column.Labels.ContainsKey(choice) ? choice : throw Cannot(text, column)).ToArray();
            case ColumnType.Guid:
                return Guid.TryParse(text, out var id) ? id : throw Cannot(text, column);
            default:
                throw DataverseError.Syntax("CRM do not support direct update of Entity Reference properties, Use Navigation properties instead.");
        }

        DataverseError Cannot(string literal, ColumnModel to) => DataverseError.Payload(table.SetName,
            $"Microsoft.OData.ODataException: Cannot convert the literal '{literal}' to the expected type '{EdmType(to)}'.");
        static DataverseError NoDate() => new(400, "0x80040239", "DateTime is less than minumum value supported by CrmDateTime. " +
            "Actual value: 01/01/0001 00:00:00, Minimum value supported: 01/01/1753 00:00:00");
    }

    /// <summary>From a condition value in FetchXML or a filter. A lookup is compared by its ID only.</summary>
    public static object FromText(TableModel table, ColumnModel column, string text)
    {
        object? value = column.Type switch
        {
            ColumnType.Text or ColumnType.Memo => text,
            ColumnType.Integer or ColumnType.Choice or ColumnType.State or ColumnType.Status or ColumnType.Choices =>
                int.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var number) ? number : null,
            ColumnType.BigInt => long.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var large) ? large : null,
            ColumnType.Decimal => decimal.TryParse(text, NumberStyles.Float, Invariant, out var exact) ? exact : null,
            ColumnType.Double => double.TryParse(text, NumberStyles.Float, Invariant, out var floating) ? floating : null,
            ColumnType.Boolean => text.ToLowerInvariant() switch { "1" or "true" => true, "0" or "false" => false, _ => null },
            ColumnType.DateTime => ParseDate(text) ?? throw new DataverseError(400, "0x80040239",
                $"The date-time format for {text} is invalid, or value is outside the supported range."),
            ColumnType.DateOnly => ParseDate(text) is { } date ? DateOnly.FromDateTime(date) : null,
            // An empty ID is an accepted value that equals nothing.
            ColumnType.Guid or ColumnType.Lookup => text.Length == 0 ? Guid.Empty : Guid.TryParse(text, out var id) ? id : null,
            _ => null,
        };
        return value ?? throw DataverseError.Condition("An exception System.FormatException was thrown while trying to convert input value " +
            $"'[REDACTED]' to attribute '{table.Name}.{column.Name}'. Expected type of attribute value: {ClrType(column)}.");
    }

    public static DateTime? ParseDate(string text) =>
        DateTimeOffset.TryParse(text, Invariant, DateTimeStyles.AssumeUniversal, out var date) && date.Year >= 1753 ? Seconds(date.UtcDateTime) : null;

    /// <summary>Order of two stored values as SQL Server sorts them: empty values first, text without regard to case.</summary>
    public static int Compare(object? a, object? b)
    {
        (a, b) = (Bare(a), Bare(b));
        if (a is null || b is null) return (a is null ? 0 : 1) - (b is null ? 0 : 1);
        if (a is string text) return Invariant.CompareInfo.Compare(text, b as string, CompareOptions.IgnoreCase);
        if (a is int[] choices) return string.CompareOrdinal(Text(choices), Text(b));
        return ((IComparable)a).CompareTo(a is DateOnly || a.GetType() == b.GetType() ? b : Convert.ChangeType(b, a.GetType(), Invariant));
    }

    public static new bool Equals(object? a, object? b) => a is not null && b is not null && Compare(a, b) == 0;

    /// <summary>A lookup counts as its ID in every comparison.</summary>
    private static object? Bare(object? value) => value is Reference reference ? reference.Id : value;

    public static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        string text => JsonValue.Create(text),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        bool flag => JsonValue.Create(flag),
        Guid id => JsonValue.Create(id.ToString("D")),
        Reference reference => JsonValue.Create(reference.Id.ToString("D")),
        _ => JsonValue.Create(Text(value)),
    };

    /// <summary>The value as the Web API writes it.</summary>
    public static string Text(object? value) => value switch
    {
        null => "",
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", Invariant),
        DateOnly date => date.ToString("yyyy-MM-dd", Invariant),
        int[] choices => string.Join(",", choices),
        Reference reference => reference.Id.ToString("D"),
        Guid id => id.ToString("D"),
        _ => Convert.ToString(value, Invariant)!,
    };

    /// <summary>The formatted value, or null for a type that has none. Names of lookups are added by the caller.</summary>
    public static string? Format(ColumnModel column, object? value) => value switch
    {
        null => null,
        int number when column.Labels.Count > 0 => column.Labels.GetValueOrDefault(number, number.ToString("N0", Invariant)),
        int[] choices => string.Join("; ", choices.Select(choice => column.Labels.GetValueOrDefault(choice))),
        int number => number.ToString("N0", Invariant),
        bool flag => column.Labels.GetValueOrDefault(flag ? 1 : 0, flag ? "Yes" : "No"),
        decimal number => number.ToString("N" + column.Precision, Invariant),
        double number => number.ToString("N2", Invariant),
        DateTime time => time.ToString("M/d/yyyy h:mm tt", Invariant),
        DateOnly date => date.ToString("M/d/yyyy", Invariant),
        _ => null,
    };

    /// <summary>A LIKE pattern of SQL Server as a regular expression: <c>%</c>, <c>_</c>, <c>[abc]</c> and <c>[^abc]</c>.</summary>
    public static Regex Like(string pattern)
    {
        var expression = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var end = pattern[i] == '[' ? pattern.IndexOf(']', i + 1) : -1;
            if (end > i + 1)
            {
                var set = pattern[(i + 1)..end];
                var negated = set.Length > 1 && set[0] == '^';
                expression.Append(negated ? "[^" : "[")
                    .Append((negated ? set[1..] : set).Replace("\\", @"\\", StringComparison.Ordinal).Replace("[", @"\[", StringComparison.Ordinal)
                        .Replace("^", @"\^", StringComparison.Ordinal)).Append(']');
                i = end;
            }
            else expression.Append(pattern[i] switch { '%' => ".*", '_' => ".", _ => Regex.Escape(pattern[i].ToString()) });
        }
        return new Regex(expression.Append(@"\z").ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);
    }

    private static DateTime Seconds(DateTime time) => new(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static decimal Round(ColumnModel column, decimal value) => Math.Round(value, column.Precision, MidpointRounding.AwayFromZero);

    private static string EdmType(ColumnModel column) => column.Type switch
    {
        ColumnType.Integer or ColumnType.Choice or ColumnType.State or ColumnType.Status => "Edm.Int32",
        ColumnType.BigInt => "Edm.Int64",
        ColumnType.Decimal => "Edm.Decimal",
        ColumnType.Double => "Edm.Double",
        ColumnType.Boolean => "Edm.Boolean",
        ColumnType.DateOnly => "Edm.Date",
        ColumnType.Guid => "Edm.Guid",
        _ => "Edm.String",
    };

    private static string ClrType(ColumnModel column) => column.Type switch
    {
        ColumnType.Guid or ColumnType.Lookup => "System.Guid",
        ColumnType.Boolean => "System.Boolean",
        ColumnType.Decimal => "System.Decimal",
        ColumnType.Double => "System.Double",
        ColumnType.BigInt => "System.Int64",
        _ => "System.Int32",
    };
}
