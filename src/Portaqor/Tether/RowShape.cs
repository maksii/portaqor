using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Portaqor.Tether;

/// <summary>
/// The columns that a query returns, and how each one is found in the JSON of the Web API. A row has its ID and a value for every column that was asked
/// for, null when Dataverse left it out, and nothing else.
/// </summary>
internal sealed class RowShape(TableInfo table)
{
    private const string LookupTable = "@Microsoft.Dynamics.CRM.lookuplogicalname";
    private const string Formatted = "@OData.Community.Display.V1.FormattedValue";

    private readonly byte[] _key = Encoding.UTF8.GetBytes(table.PrimaryKey);
    private readonly List<Cell> _cells = [];

    private sealed record Cell(ColumnInfo Column, string Name, byte[] Property, byte[] Target, byte[] Label, FrozenSet<string>? Named, bool HasLabel);

    /// <summary>Adds a column.</summary>
    /// <param name="column">The column.</param>
    /// <param name="alias">Alias of the joined table, or null for the main table.</param>
    /// <param name="named">
    /// For a lookup: the tables whose rows may be named by their label. Null: all. Otherwise a label would tell the name of a row that nobody checked.
    /// </param>
    public void Add(ColumnInfo column, string? alias, FrozenSet<string>? named)
    {
        var name = alias is null ? column.Name : $"{alias}.{column.Name}";
        if (_cells.Any(cell => cell.Name == name)) return;
        var property = alias is null && column.Kind is ColumnKind.Lookup ? $"_{column.Name}_value" : name;
        var hasLabel = column.Kind is ColumnKind.Choice or ColumnKind.Choices || (column.Kind is ColumnKind.Lookup && named?.Count != 0);
        _cells.Add(new Cell(column, name, Bytes(property), Bytes(property + LookupTable), Bytes(property + Formatted), named, hasLabel));

        static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    }

    /// <summary>For <c>$select</c>.</summary>
    public string Select => string.Join(',', _cells.Where(cell => !cell.Name.Contains('.', StringComparison.Ordinal)).Select(cell => Encoding.UTF8.GetString(cell.Property)));

    /// <summary>The rows of an answer with a list.</summary>
    public List<Row> ReadAll(JsonElement? answer) => Guard(() =>
    {
        var items = answer!.Value.GetProperty("value"u8);
        var rows = new List<Row>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray()) rows.Add(Read(item));
        return rows;
    });

    /// <summary>One row, for an answer that is a row.</summary>
    public Row ReadOne(JsonElement answer) => Guard(() => Read(answer));

    /// <summary>The ID of a row in an answer.</summary>
    public Guid IdOf(JsonElement item) => item.GetProperty(_key).GetGuid();

    private static T Guard<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new PortaqorException(ErrorCode.Failed, "Dataverse sent a row in another form than expected.", exception);
        }
    }

    private Row Read(JsonElement item)
    {
        var id = IdOf(item);
        // Dataverse sends the ID always, so a type can have it without naming it in the query.
        var values = new Dictionary<string, object?>(_cells.Count + 2, StringComparer.Ordinal) { [table.PrimaryKey] = id };
        foreach (var cell in _cells)
        {
            var value = item.TryGetProperty(cell.Property, out var json) && json.ValueKind is not JsonValueKind.Null ? Value(cell, json, item) : null;
            values[cell.Name] = value;
            if (!cell.HasLabel) continue;
            var isNamed = value is not RowReference reference || cell.Named?.Contains(reference.Table) != false;
            values[$"{cell.Name}@label"] = isNamed && item.TryGetProperty(cell.Label, out var label) ? label.GetString() : null;
        }

        if (item.TryGetProperty("@odata.etag"u8, out var version)) values[Row.VersionColumn] = version.GetString();
        return new Row(table.Name, id, values);
    }

    private static object Value(Cell cell, JsonElement json, JsonElement item) => cell.Column.Kind switch
    {
        ColumnKind.Text => json.GetString()!,
        ColumnKind.Number => json.TryGetInt32(out var number) ? (object)number : json.GetInt64(),
        ColumnKind.Decimal => json.TryGetDecimal(out var exact) ? (object)exact : json.GetDouble(),
        ColumnKind.YesNo => json.GetBoolean(),
        ColumnKind.Choice => json.GetInt32(),
        ColumnKind.Choices => json.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(choice => int.Parse(choice, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)).ToArray(),
        ColumnKind.Time => json.GetDateTimeOffset().ToUniversalTime(),
        ColumnKind.Date => DateOnly.ParseExact(json.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        ColumnKind.Id => json.GetGuid(),
        ColumnKind.Lookup => new RowReference(TargetOf(cell, item), json.GetGuid()),
        _ => throw new InvalidOperationException($"The column '{cell.Name}' cannot be read."),
    };

    private static string TargetOf(Cell cell, JsonElement item) =>
        item.TryGetProperty(cell.Target, out var target) && target.GetString() is { } name ? name
        : cell.Column.Targets is [var only] ? only
        : throw new InvalidOperationException($"The table of the lookup '{cell.Name}' is missing.");
}
