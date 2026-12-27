using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>
/// Compares a value in this process as Dataverse would, or stricter: a value of another type than the condition has never fits, and text must be
/// equal in every letter.
/// </summary>
internal static class LocalCompare
{
    /// <summary>For a value that Dataverse returned.</summary>
    public static bool Holds(Compare condition, object? value) => condition.Operator switch
    {
        CompareOperator.IsNull => value is null,
        CompareOperator.IsNotNull => value is not null,
        _ => value is not null && condition.Values.Any(wanted => Order(value, wanted) is { } order && Fits(condition.Operator, order)),
    };

    /// <summary>For a value that is about to be written. What Dataverse would change while it stores the value counts as unknown.</summary>
    public static bool HoldsAfterWrite(Compare condition, object? value) => value switch
    {
        // An empty text and an empty list of choices are stored as no value, so neither "null" nor "not null" is certain.
        string text when string.IsNullOrWhiteSpace(text) => false,
        int[] { Length: 0 } => false,
        // A number is rounded to the precision of the column, which is not known here: the answer must be the same below and above it.
        decimal number => HoldsAtAnyPrecision(condition, number),
        double number => ToDecimal(number) is { } exact && (double)exact == number && HoldsAtAnyPrecision(condition, exact),
        // Dataverse keeps whole seconds.
        DateTimeOffset time => Holds(condition, time) && Holds(condition, time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond))),
        _ => Holds(condition, value),
    };

    private static bool HoldsAtAnyPrecision(Compare condition, decimal number)
    {
        if (!Holds(condition, number)) return false;
        if (decimal.IsInteger(number)) return true;
        if (!Holds(condition, decimal.Floor(number)) || !Holds(condition, decimal.Ceiling(number))) return false;
        // A list can contain both ends of this interval and still omit a rounded value between them.
        if (condition.Operator is CompareOperator.In)
        {
            for (var scale = 1; scale < number.Scale; scale++)
                if (!Holds(condition, decimal.Round(number, scale)) || !Holds(condition, decimal.Round(number, scale, MidpointRounding.AwayFromZero))) return false;
        }

        return true;
    }

    private static bool Fits(CompareOperator @operator, int order) => @operator switch
    {
        CompareOperator.Equal or CompareOperator.In => order == 0,
        CompareOperator.LessThan => order < 0,
        CompareOperator.LessOrEqual => order <= 0,
        CompareOperator.GreaterThan => order > 0,
        CompareOperator.GreaterOrEqual => order >= 0,
        _ => false,
    };

    /// <summary>Null when the two cannot be compared.</summary>
    private static int? Order(object left, object right) => (left, right) switch
    {
        (Guid a, Guid b) => a.CompareTo(b),
        (RowReference a, Guid b) => a.Id.CompareTo(b),
        (string a, string b) => string.CompareOrdinal(a, b),
        (bool a, bool b) => a.CompareTo(b),
        (DateTimeOffset a, DateTimeOffset b) => a.CompareTo(b),
        (DateOnly a, DateOnly b) => a.CompareTo(b),
        _ => ToDecimal(left) is { } a && ToDecimal(right) is { } b ? a.CompareTo(b) : null,
    };

    private static decimal? ToDecimal(object value) => value switch
    {
        int number => number,
        long number => number,
        decimal number => number,
        double number when Math.Abs(number) < 1e28 => (decimal)number,
        _ => null,
    };
}
