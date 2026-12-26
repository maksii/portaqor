using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace Portaqor;

/// <summary>Reads the columns and values that a consumer wants to write.</summary>
internal static class RowValues
{
    // Filled once for each type and never changed afterwards, like the caches of System.Text.Json.
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<Member>> Members = new();

    /// <summary>
    /// Returns a new dictionary by logical column name, with the value types of <see cref="ColumnConverter"/>. An invalid name or
    /// type throws <see cref="InvalidOperationException"/>; nothing is dropped silently. Whether a column is declared is checked
    /// by the caller.
    /// </summary>
    public static Dictionary<string, object?> From(object values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        switch (values)
        {
            case IReadOnlyDictionary<string, object?> dictionary:
                foreach (var (column, value) in dictionary) Add(result, column, value);
                break;
            case IDictionary<string, object?> dictionary:
                foreach (var (column, value) in dictionary) Add(result, column, value);
                break;
            case IEnumerable or string or ValueType:
                throw new InvalidOperationException($"{values.GetType().Name} is not a row. Use an object with one property for each column, or a dictionary from column to object.");
            default:
                foreach (var member in Members.GetOrAdd(values.GetType(), Compile)) Add(result, member.Column, member.Get(values));
                break;
        }

        return result;
    }

    private static void Add(Dictionary<string, object?> result, string column, object? value)
    {
        if (!Names.IsColumn(column)) throw new InvalidOperationException($"'{column}' is not a column name. Use {Names.ColumnForm}.");
        if (!result.TryAdd(column, ColumnConverter.FromConsumer(value, column)))
            throw new InvalidOperationException($"Column '{column}' is written twice.");
    }

    private static IReadOnlyList<Member> Compile(Type type) =>
    [
        .. from property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
           where property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0 && !ConsumerType.IsIgnored(property)
           select new Member(ConsumerType.ColumnName(property), Getter(type, property)),
    ];

    private static Func<object, object?> Getter(Type type, PropertyInfo property)
    {
        var row = Expression.Parameter(typeof(object), "row");
        var value = Expression.Property(Expression.Convert(row, type), property);
        return Expression.Lambda<Func<object, object?>>(Expression.Convert(value, typeof(object)), row).Compile();
    }

    private sealed record Member(string Column, Func<object, object?> Get);
}
