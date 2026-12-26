using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Portaqor;

/// <summary>One property of a consumer's result type and the column behind it.</summary>
/// <param name="Name">Key in <see cref="Row.Values"/>, such as <c>acc.name</c> or <c>statuscode@label</c>.</param>
/// <param name="Alias">Alias of the joined table, or null for the main table.</param>
/// <param name="Column">Logical name. Null for the row version.</param>
/// <param name="IsLabel">The text of a choice or lookup instead of its value.</param>
internal sealed record MappedColumn(string Name, string? Alias, string? Column, bool IsLabel)
{
    public static MappedColumn Parse(string name)
    {
        if (name == Row.VersionColumn) return new MappedColumn(name, null, null, false);
        var rest = name;
        string? alias = null;
        if (rest.IndexOf('.', StringComparison.Ordinal) is > 0 and var dot) (alias, rest) = (rest[..dot], rest[(dot + 1)..]);
        var isLabel = rest.EndsWith("@label", StringComparison.Ordinal);
        if (isLabel) rest = rest[..^"@label".Length];
        return Names.IsColumn(rest)
            ? new MappedColumn(name, alias, rest, isLabel)
            : throw new InvalidOperationException($"'{name}' does not name a column. Use {Names.ColumnForm}, or mark the property with [JsonIgnore].");
    }
}

/// <summary>Creates a consumer's result type from a row. Compiled once for each type, on first use.</summary>
internal static class RowMapper<T> where T : class
{
    private static readonly Lazy<Shape> Compiled = new(Compile);

    /// <summary>What the type needs. Empty for <see cref="Row"/>, which takes whatever was read.</summary>
    public static IReadOnlyList<MappedColumn> Columns => Compiled.Value.Columns;

    /// <summary>Throws <see cref="InvalidOperationException"/> when a column was not read or has another type.</summary>
    public static T Read(Row row) => Compiled.Value.Create(row);

    private static Shape Compile()
    {
        if (typeof(T) == typeof(Row)) return new Shape([], row => (T)(object)row);

        var row = Expression.Parameter(typeof(Row), "row");
        var columns = new List<MappedColumn>();
        var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetIndexParameters().Length == 0)
            .ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
        var constructor = ConsumerType.Constructor(typeof(T));
        var arguments = new List<Expression>();
        foreach (var parameter in constructor.GetParameters())
        {
            if (!properties.Remove(parameter.Name!, out var property))
                throw new InvalidOperationException($"{typeof(T).Name}: the constructor parameter '{parameter.Name}' has no property of the same name.");
            arguments.Add(ConsumerType.IsIgnored(property) ? Expression.Default(parameter.ParameterType) : Value(property, parameter.ParameterType));
        }

        var bindings = properties.Values
            .Where(property => property.SetMethod is { IsPublic: true } && !ConsumerType.IsIgnored(property))
            .Select(property => Expression.Bind(property, Value(property, property.PropertyType)))
            .ToList();
        if (columns.Count == 0) throw new InvalidOperationException($"{typeof(T).Name} has no property to read a column into.");
        var body = Expression.MemberInit(Expression.New(constructor, arguments), bindings);
        return new Shape(columns, Expression.Lambda<Func<Row, T>>(body, row).Compile());

        Expression Value(PropertyInfo property, Type type)
        {
            var column = MappedColumn.Parse(ConsumerType.ColumnName(property));
            columns.Add(column);
            return Expression.Call(row, nameof(Row.Get), [type], Expression.Constant(column.Name));
        }
    }

    private sealed record Shape(IReadOnlyList<MappedColumn> Columns, Func<Row, T> Create);
}

/// <summary>The naming and constructor rules shared by reading and writing.</summary>
internal static class ConsumerType
{
    // The rule of the documentation: [JsonPropertyName], otherwise the property name in lower case.
#pragma warning disable CA1308 // Dataverse names are lower case.
    public static string ColumnName(PropertyInfo property) =>
        property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name.ToLowerInvariant();
#pragma warning restore CA1308

    public static bool IsIgnored(PropertyInfo property) =>
        property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always };

    public static ConstructorInfo Constructor(Type type)
    {
        if (type.IsAbstract) throw new InvalidOperationException($"{type.Name} is abstract. Read into a class or record.");
        var all = type.GetConstructors();
        return all.SingleOrDefault(constructor => constructor.GetCustomAttribute<JsonConstructorAttribute>() is not null)
            ?? (all.Length == 1 ? all[0] : all.SingleOrDefault(constructor => constructor.GetParameters().Length == 0))
            ?? throw new InvalidOperationException($"{type.Name} needs one public constructor, one without parameters, or [JsonConstructor].");
    }
}
