using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portaqor;

/// <summary>A row without a type of its own.</summary>
[JsonConverter(typeof(RowJsonConverter))]
public sealed class Row
{
    /// <summary>Key of the row version among the values.</summary>
    internal const string VersionColumn = "@version";

    /// <summary>
    /// The values must already have the types described at <see cref="ColumnConverter"/>. Keys are <c>column</c>,
    /// <c>column@label</c>, the same behind <c>alias.</c>, and <see cref="VersionColumn"/>.
    /// </summary>
    internal Row(string table, Guid id, IReadOnlyDictionary<string, object?> values)
    {
        Table = table;
        Id = id;
        Values = values;
    }

    /// <summary>
    /// Makes a row, for a test of code that reads one. It is no row of Dataverse: nothing checks that the table, its columns or the ID exist.
    /// </summary>
    /// <param name="table">Logical name of the table.</param>
    /// <param name="id">ID of the row.</param>
    /// <param name="values">
    /// Every column that the code reads, named as described at <see cref="IRecord"/>, such as <c>statuscode</c>, <c>statuscode@label</c>,
    /// <c>alias.column</c> or <c>@version</c>. An empty column is null. Values have the types that can be written: text, a number, true or false, a
    /// Guid, a <see cref="RowReference"/>, a DateTimeOffset, a DateOnly, a choice or an int[]. A column that is missing here throws in
    /// <see cref="Get{T}"/>, like one that was not read. A row of Dataverse always has its primary key too, so add it if the code reads it as a column.
    /// </param>
    public static Row Create(string table, Guid id, IReadOnlyDictionary<string, object?> values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(values);
        var copy = new Dictionary<string, object?>(values.Count, StringComparer.Ordinal);
        foreach (var (column, value) in values)
        {
            if (string.IsNullOrWhiteSpace(column)) throw new ArgumentException("Every column needs a name.", nameof(values));
            copy.Add(column, ColumnConverter.FromConsumer(value, column) switch
            {
                // Dataverse sends small whole numbers without telling their type, and its rows are read once.
                long number and >= int.MinValue and <= int.MaxValue => (int)number,
                int[] choices => choices.ToArray(),
                var other => other,
            });
        }

        return new Row(table, id, copy);
    }

    /// <summary>Table of the row.</summary>
    public string Table { get; }

    /// <summary>ID of the row.</summary>
    public Guid Id { get; }

    internal IReadOnlyDictionary<string, object?> Values { get; }

    /// <summary>
    /// Value of a column, named as described at <see cref="IRecord"/>. An empty column gives null, or the default of a value
    /// type; use <c>Get&lt;int?&gt;</c> to tell them apart. A column that was not read throws.
    /// </summary>
    public T? Get<T>(string column)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        return Values.TryGetValue(column, out var value)
            ? ColumnConverter.To<T>(value, column)
            : throw new InvalidOperationException($"Column '{column}' of table '{Table}' was not read. Declare it, and name it in the query. The name of a linked row also needs ReadsFrom.");
    }
}

/// <summary>Writes a row as an object of its columns. Without it, only its table and ID would reach the page.</summary>
internal sealed class RowJsonConverter : JsonConverter<Row>
{
    public override Row Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("A row cannot be read back from JSON. Return a type of your own from a step.");

    public override void Write(Utf8JsonWriter writer, Row value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (column, content) in value.Values)
        {
            writer.WritePropertyName(column);
            JsonSerializer.Serialize(writer, content, content?.GetType() ?? typeof(object), options);
        }

        writer.WriteEndObject();
    }
}
