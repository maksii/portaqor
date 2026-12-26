using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Portaqor.Echo;

/// <summary>
/// The place of an event. Events are read in this order. It follows the start of transactions and not their end, so a change with a higher
/// version can come first.
/// </summary>
internal readonly record struct EventPosition(ulong Transaction, long Number) : IComparable<EventPosition>
{
    public static bool operator <(EventPosition left, EventPosition right) => left.CompareTo(right) < 0;

    public static bool operator >(EventPosition left, EventPosition right) => left.CompareTo(right) > 0;

    public static bool operator <=(EventPosition left, EventPosition right) => left.CompareTo(right) <= 0;

    public static bool operator >=(EventPosition left, EventPosition right) => left.CompareTo(right) >= 0;

    public int CompareTo(EventPosition other) =>
        Transaction == other.Transaction ? Number.CompareTo(other.Number) : Transaction.CompareTo(other.Transaction);

    /// <summary>
    /// The position as a page keeps it. The mark names the history: after a restore or a failover the numbers can repeat, and without it a page
    /// would silently miss events until they pass its old position.
    /// </summary>
    public string ToText(string mark) => string.Create(CultureInfo.InvariantCulture, $"{mark}.{Transaction}.{Number}");

    /// <summary>False for another history, and for everything that Portaqor did not write.</summary>
    public static bool TryRead(string? text, string mark, [NotNullWhen(true)] out EventPosition? position)
    {
        position = null;
        // Mark, 20 and 19 digits.
        if (text is null or { Length: > 64 } || text.Split('.') is not [var history, var transaction, var number] || history != mark) return false;
        if (!ulong.TryParse(transaction, NumberStyles.None, CultureInfo.InvariantCulture, out var tx)) return false;
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return false;
        position = new EventPosition(tx, seq);
        return true;
    }
}
