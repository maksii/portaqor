using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// The columns that <c>StampOriginator</c> names, filled by Portaqor and never by a page. Threshold uses it for checked writes and Tether for writes
/// of the application.
/// </summary>
internal static class OriginatorStamp
{
    /// <summary>The values for one write. A new row also gets the column for changes.</summary>
    /// <remarks><c>stamp</c>: Null when the table has none.</remarks>
    public static IEnumerable<KeyValuePair<string, object?>> For(StampDefinition? stamp, TableInfo table, CallState call, bool creating)
    {
        if (stamp is null) return [];
        return new[] { creating ? stamp.OnCreate : null, stamp.OnUpdate }.OfType<string>().Distinct()
            .Select(column => KeyValuePair.Create(column, Value(table.Columns[column], call)));
    }

    /// <summary>What is said about a stamp column that decides about access: at the start, to staff, and to whoever would update a row.</summary>
    public static string Decides(string table, string column, string what) =>
        $"StampOriginator({table}): '{column}' decides about access ({what}), so it cannot name the originator.";

    /// <summary>Why the column cannot hold an originator, or null.</summary>
    public static string? Problem(TableInfo table, string column) =>
        !table.TryGetColumn(column, out var info) ? $"the table '{table.Name}' has no column '{column}'."
            : info.Kind is ColumnKind.Text || (info.Kind is ColumnKind.Lookup && info.Targets.Contains("contact")) ? null
            : $"'{column}' must be a text or a lookup to contact.";

    // Nobody but a contact has a row. The lookup is then emptied, or it would still name the person who came before.
    private static object? Value(ColumnInfo column, CallState call) => column.Kind is ColumnKind.Lookup
        ? call.Originator is { Kind: OriginatorKind.Contact, ContactId: { } contact } ? new RowReference("contact", contact) : null
        : OriginatorText.Of(call);
}
