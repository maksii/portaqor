namespace Portaqor;

/// <summary>
/// Converts between Dataverse column values and consumer types. A value inside Portaqor is null or one of: <see cref="string"/>,
/// <see cref="bool"/>, <see cref="int"/> (whole number, choice), <see cref="long"/>, <see cref="decimal"/>, <see cref="double"/>,
/// <see cref="Guid"/> (ID), <see cref="RowReference"/> (lookup), <see cref="DateTimeOffset"/> in UTC, <see cref="DateOnly"/>,
/// <see cref="int"/>[] (several choices).
/// </summary>
internal static class ColumnConverter
{
    /// <summary>Reads a value as the type of a consumer's property.</summary>
    public static T? To<T>(object? value, string column)
    {
        if (value is null) return default;
        if (value is T same) return same;
        var converted = Convert(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
        return converted is null
            ? throw new InvalidOperationException($"Column '{column}' holds {value.GetType().Name} and cannot be read as {typeof(T).Name}.")
            : (T)converted;
    }

    /// <summary>
    /// Brings a value written by a consumer to the types above. Anything else throws: objects and lists of objects would create
    /// related rows that nobody checked.
    /// </summary>
    public static object? FromConsumer(object? value, string column) => value switch
    {
        null or string or bool or int or long or decimal or double or Guid or RowReference or DateOnly or int[] => value,
        DateTimeOffset time => time.ToUniversalTime(),
        Enum choice => ToNumber(choice, column),
        _ => throw new InvalidOperationException(
            $"Column '{column}' cannot be written with a {value.GetType().Name}. Use text, a number, true or false, a Guid, a RowReference, a DateTimeOffset, a DateOnly, a choice or an int[]."),
    };

    private static object? Convert(object value, Type target) => value switch
    {
        int number when target.IsEnum => Enum.ToObject(target, number),
        int number when target == typeof(long) => (long)number,
        int number when target == typeof(decimal) => (decimal)number,
        int number when target == typeof(double) => (double)number,
        long number when target == typeof(decimal) => (decimal)number,
        decimal number when target == typeof(double) => (double)number,
        RowReference reference when target == typeof(Guid) => reference.Id,
        DateTimeOffset time when target == typeof(DateTime) => time.UtcDateTime,
        DateOnly date when target == typeof(DateTime) => date.ToDateTime(TimeOnly.MinValue),
        _ => null,
    };

    private static int ToNumber(Enum choice, string column)
    {
        try
        {
            return System.Convert.ToInt32(choice, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException($"Column '{column}': the choice {choice} is not a number that Dataverse can store.");
        }
    }
}
