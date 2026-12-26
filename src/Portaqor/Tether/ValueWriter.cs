using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Tether;

/// <summary>
/// Writes the values of a row as the Web API wants them, by the kind of each column. A value that does not fit is a mistake of the handler and throws
/// <see cref="InvalidOperationException"/>. Singleton, safe for concurrent use.
/// </summary>
internal sealed class ValueWriter(ITableCatalog catalog)
{
    /// <summary>The body for one row.</summary>
    /// <param name="environment">The environment.</param>
    /// <param name="table">Table of the row.</param>
    /// <param name="values">By column, with the types of <c>ColumnConverter</c>.</param>
    /// <param name="newId">ID of a new row. Null for an update.</param>
    /// <param name="cancellationToken">Ends the wait for metadata.</param>
    public async Task<ReadOnlyMemory<byte>> WriteAsync(
        EnvironmentRuntime environment, TableInfo table, IReadOnlyDictionary<string, object?> values, Guid? newId, CancellationToken cancellationToken)
    {
        var sets = await FindSetsAsync(environment, table, [values], cancellationToken);
        var body = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            if (newId is { } id) writer.WriteString(table.PrimaryKey, id);
            Write(writer, table, values, sets, newId is not null);
            writer.WriteEndObject();
        }

        return body.WrittenMemory;
    }

    /// <summary>The body of a bulk message.</summary>
    /// <param name="environment">The environment.</param>
    /// <param name="table">Table of all rows.</param>
    /// <param name="rows">ID and values of each row.</param>
    /// <param name="creating">The rows are new.</param>
    /// <param name="cancellationToken">Ends the wait for metadata.</param>
    public async Task<ReadOnlyMemory<byte>> WriteManyAsync(
        EnvironmentRuntime environment, TableInfo table, IReadOnlyList<RowToWrite> rows, bool creating, CancellationToken cancellationToken)
    {
        var sets = await FindSetsAsync(environment, table, rows.Select(row => row.Values), cancellationToken);
        var body = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("Targets"u8);
            foreach (var row in rows) WriteTyped(writer, table, row, sets, creating);

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return body.WrittenMemory;
    }

    /// <summary>One row as a parameter of a message.</summary>
    public async Task<ReadOnlyMemory<byte>> WriteTargetAsync(EnvironmentRuntime environment, TableInfo table, RowToWrite row, bool creating, CancellationToken cancellationToken)
    {
        var sets = await FindSetsAsync(environment, table, [row.Values], cancellationToken);
        var body = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(body)) WriteTyped(writer, table, row, sets, creating);
        return body.WrittenMemory;
    }

    /// <summary>Address parts of the tables that the lookups point to.</summary>
    private async Task<Dictionary<string, string>> FindSetsAsync(
        EnvironmentRuntime environment, TableInfo table, IEnumerable<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
    {
        var sets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (column, value) in rows.SelectMany(row => row))
        {
            if (value is null || !table.TryGetColumn(column, out var info) || info.Kind is not ColumnKind.Lookup) continue;
            var target = TargetOf(table, info, value).Table;
            if (sets.ContainsKey(target)) continue;
            var found = await catalog.FindAsync(environment, target, cancellationToken) ?? throw new InvalidOperationException($"Dataverse '{environment.Name}' has no table '{target}'.");
            sets.Add(target, found.EntitySet);
        }

        return sets;
    }

    private static void WriteTyped(Utf8JsonWriter writer, TableInfo table, RowToWrite row, Dictionary<string, string> sets, bool creating)
    {
        writer.WriteStartObject();
        writer.WriteString("@odata.type"u8, $"Microsoft.Dynamics.CRM.{table.Name}");
        writer.WriteString(table.PrimaryKey, row.Id);
        Write(writer, table, row.Values, sets, creating);
        writer.WriteEndObject();
    }

    private static void Write(Utf8JsonWriter writer, TableInfo table, IReadOnlyDictionary<string, object?> values, Dictionary<string, string> sets, bool creating)
    {
        foreach (var (name, value) in values)
        {
            if (!table.TryGetColumn(name, out var column)) throw new InvalidOperationException($"The table '{table.Name}' has no column '{name}'.");
            if (ProtectedNames.IsSecretColumn(table.Name, name) || name == table.PrimaryKey || !(creating ? column.CanCreate : column.CanUpdate))
                throw new InvalidOperationException($"The column '{name}' of '{table.Name}' cannot be written.");
            if (column.Kind is ColumnKind.Lookup) WriteLookup(writer, table, column, value, sets);
            else WriteValue(writer, table, column, value);
        }
    }

    private static void WriteLookup(Utf8JsonWriter writer, TableInfo table, ColumnInfo column, object? value, Dictionary<string, string> sets)
    {
        if (value is null)
        {
            // Every name of a lookup to several tables clears the same column.
            writer.WriteNull($"{Navigation(table, column, column.Targets.FirstOrDefault(column.NavigationProperties.ContainsKey) ?? "")}@odata.bind");
            return;
        }

        var target = TargetOf(table, column, value);
        writer.WriteString($"{Navigation(table, column, target.Table)}@odata.bind", $"/{sets[target.Table]}({target.Id:D})");
    }

    private static string Navigation(TableInfo table, ColumnInfo column, string target) => column.NavigationProperties.TryGetValue(target, out var name) ? name
        : throw new InvalidOperationException($"The lookup '{column.Name}' of '{table.Name}' cannot be written.");

    private static RowReference TargetOf(TableInfo table, ColumnInfo column, object value) => value switch
    {
        Guid id when column.Targets is [var only] => new RowReference(only, id),
        Guid => throw new InvalidOperationException($"The lookup '{column.Name}' of '{table.Name}' can point to {string.Join(", ", column.Targets)}. Write a RowReference."),
        RowReference reference when column.Targets.Contains(reference.Table) => reference,
        RowReference reference => throw new InvalidOperationException($"The lookup '{column.Name}' of '{table.Name}' cannot point to '{reference.Table}'."),
        _ => throw Unfit(table, column, value),
    };

    private static void WriteValue(Utf8JsonWriter writer, TableInfo table, ColumnInfo column, object? value)
    {
        writer.WritePropertyName(column.Name);
        switch (column.Kind, value)
        {
            case (_, null):
            case (ColumnKind.Choices, int[] { Length: 0 }):
                writer.WriteNullValue();
                break;
            case (ColumnKind.Text, string text):
                writer.WriteStringValue(text);
                break;
            case (ColumnKind.Number or ColumnKind.Decimal or ColumnKind.Choice, int number):
                writer.WriteNumberValue(number);
                break;
            case (ColumnKind.Number or ColumnKind.Decimal, long number):
                writer.WriteNumberValue(number);
                break;
            case (ColumnKind.Decimal, decimal number):
                writer.WriteNumberValue(number);
                break;
            case (ColumnKind.Decimal, double number) when double.IsFinite(number):
                writer.WriteNumberValue(number);
                break;
            case (ColumnKind.YesNo, bool flag):
                writer.WriteBooleanValue(flag);
                break;
            case (ColumnKind.Choices, int[] choices):
                writer.WriteStringValue(string.Join(',', choices.Select(choice => choice.ToString(CultureInfo.InvariantCulture))));
                break;
            case (ColumnKind.Time, DateTimeOffset time):
                writer.WriteStringValue(time.UtcDateTime);
                break;
            case (ColumnKind.Date, DateOnly date):
                writer.WriteStringValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            case (ColumnKind.Id, Guid id):
                writer.WriteStringValue(id);
                break;
            default:
                throw Unfit(table, column, value);
        }
    }

    private static InvalidOperationException Unfit(TableInfo table, ColumnInfo column, object value) =>
        new($"The column '{column.Name}' of '{table.Name}' holds {column.Kind} and cannot take a {value.GetType().Name}.{Takes(column.Kind)}");

    /// <summary>For the refusal of a value: which type the column takes, where two types are easy to confuse.</summary>
    internal static string Takes(ColumnKind kind) => kind switch
    {
        ColumnKind.Time => " A date-and-time column takes a DateTimeOffset.",
        ColumnKind.Date => " A date-only column takes a DateOnly.",
        _ => "",
    };
}
