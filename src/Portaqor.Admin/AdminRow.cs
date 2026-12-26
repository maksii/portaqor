using System.Data.Common;
using System.Text.Json;

namespace Portaqor.Admin;

/// <summary>One row of a list, by column name. A wrong name throws, so the test of a page finds it.</summary>
internal sealed class AdminRow(IReadOnlyDictionary<string, int> columns, object[] values)
{
    public string? Text(string column) => Value(column) as string;

    public Guid? Id(string column) => Value(column) as Guid?;

    public DateTime? Time(string column) => Value(column) as DateTime?;

    public TimeSpan? Duration(string column) => Value(column) as TimeSpan?;

    public bool Is(string column) => Value(column) is true;

    public IReadOnlyList<string> Texts(string column) => Value(column) as string[] ?? [];

    public long? Number(string column) => Value(column) switch
    {
        null => null,
        long number => number,
        int number => number,
        short number => number,
        var other => throw new InvalidOperationException($"{column} is {other.GetType().Name} and not a number."),
    };

    /// <summary>A jsonb column. Null when it is empty.</summary>
    public JsonElement? Json(string column)
    {
        if (Text(column) is not { } text) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static async Task<IReadOnlyList<AdminRow>> ReadAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        var columns = Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, index => index, StringComparer.Ordinal);
        var rows = new List<AdminRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(new AdminRow(columns, values));
        }

        return rows;
    }

    private object? Value(string column) => values[columns[column]] is var value and not DBNull ? value : null;
}
