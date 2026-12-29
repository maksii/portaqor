using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Portaqor.Definitions;

/// <summary>
/// Says in TypeScript what the JSON of consumer types looks like. It asks System.Text.Json with the options that calls use, so names, required fields and
/// null are those of the running service. First <see cref="Add"/> every type, then read <see cref="Text(Type, bool)"/> and <see cref="Declarations"/>.
/// </summary>
internal sealed partial class TypeScriptTypes
{
    /// <summary>What the file itself uses, and what TypeScript does not take as the name of a type.</summary>
    private static readonly HashSet<string> Taken =
    [
        with(StringComparer.Ordinal),
        "Contract", "Blob", "any", "bigint", "boolean", "never", "null", "number", "object", "string", "symbol", "undefined", "unknown", "void",
        "await", "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export", "extends",
        "false", "finally", "for", "function", "if", "implements", "import", "in", "instanceof", "interface", "let", "new", "package", "private",
        "protected", "public", "return", "static", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "while", "with", "yield",
    ];

    private static readonly HashSet<Type> Texts =
    [
        typeof(string), typeof(char), typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(Uri), typeof(Version),
        typeof(byte[]), typeof(Memory<byte>), typeof(ReadOnlyMemory<byte>),
    ];

    private static readonly HashSet<Type> Numbers =
    [
        typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(Int128), typeof(UInt128),
        typeof(Half), typeof(float), typeof(double), typeof(decimal),
    ];

    private readonly NullabilityInfoContext _nullability = new();

    /// <summary>Every type that needs a declaration, as the service reads it and as it writes it.</summary>
    private readonly HashSet<Shape> _shapes = [];
    private readonly Queue<Shape> _open = [];

    /// <summary>Null until all types are known. Until then a type is written with its .NET name.</summary>
    private Dictionary<Shape, string>? _names;

    /// <summary>One type in one direction.</summary>
    /// <param name="Type">Of the consumer.</param>
    /// <param name="IsInput">True for what a page sends.</param>
    private readonly record struct Shape(Type Type, bool IsInput);

    /// <summary>What a member adds to its type, also to that of the entries of a list.</summary>
    /// <param name="Nullability">Of this place in the type of the member. Null when nobody knows.</param>
    /// <param name="Handling">Of numbers.</param>
    /// <param name="Open">The same place in the generic type that declares the member.</param>
    private readonly record struct Member(NullabilityInfo? Nullability, JsonNumberHandling Handling, TypeParameterUse? Open = null);

    [GeneratedRegex(@"^[A-Za-z_$][A-Za-z0-9_$]*\z")]
    private static partial Regex SimpleName();

    public void Add(Type type, bool isInput)
    {
        if (_names is not null) throw new InvalidOperationException("The names are given already.");
        Text(type, isInput);
        while (_open.TryDequeue(out var shape)) Body(shape);
    }

    /// <summary>How a member with this type is written.</summary>
    public string Text(Type type, bool isInput) => type == typeof(OutgoingFile) ? "Blob" : Text(type, isInput, default);

    /// <summary>All declarations in the order of their names. No type can be added afterwards.</summary>
    public string Declarations()
    {
        _names ??= Names();
        var text = new StringBuilder();
        foreach (var (name, shape) in _names.GroupBy(entry => entry.Value).Select(same => (same.Key, same.First().Key)).OrderBy(entry => entry.Item1, StringComparer.Ordinal))
        {
            var (isInterface, body) = Body(shape);
            text.Append(isInterface ? $"export interface {name} {body}\n\n" : $"export type {name} = {body};\n\n");
        }

        return text.ToString();
    }

    /// <summary>A name as the key of an object.</summary>
    public static string Key(string name) => SimpleName().IsMatch(name) ? name : Quote(name);

    /// <summary>A text as a literal. The serializer escapes quotes of both kinds, so the text cannot end it.</summary>
    public static string Quote(string text) => $"'{JsonSerializer.Serialize(text)[1..^1]}'";

    private string Text(Type type, bool isInput, Member member)
    {
        if (Nullable.GetUnderlyingType(type) is { } value) return OrNull(Text(value, isInput, member));
        if (Texts.Contains(type)) return "string";
        if (type == typeof(bool)) return "boolean";
        if (Numbers.Contains(type)) return Number(isInput, member.Handling);
        if (type == typeof(Row)) return "{ [column: string]: unknown }";
        var info = Info(type, isInput);
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Enumerable:
                var entry = Entry(info, isInput, member);
                return entry.Contains(" | ", StringComparison.Ordinal) ? $"({entry})[]" : $"{entry}[]";
            case JsonTypeInfoKind.Dictionary:
                return $"{{ [key: string]: {Entry(info, isInput, member)} }}";
            case JsonTypeInfoKind.Object when info is { Properties.Count: 0, PolymorphismOptions: null }:
                // Not {}, which everything fits: a page could then send any field, or download an answer that is no file.
                return "{ [name: string]: never }";
            case JsonTypeInfoKind.Object:
                return Name(new Shape(type, isInput));
            default:
                // With a converter only its author knows the form.
                return type.IsEnum ? Name(new Shape(type, isInput)) : "unknown";
        }
    }

    private string Entry(JsonTypeInfo info, bool isInput, Member member)
    {
        var nullability = member.Nullability?.ElementType ?? member.Nullability?.GenericTypeArguments.LastOrDefault();
        var open = member.Open?.Entry();
        var text = Text(info.ElementType!, isInput, new Member(nullability, member.Handling, open));
        return !info.ElementType!.IsValueType && (open?.CanBeNull ?? nullability is { ReadState: not NullabilityState.NotNull }) ? OrNull(text) : text;
    }

    private string Name(Shape shape)
    {
        if (_names is not null) return _names[shape];
        if (_shapes.Add(shape)) _open.Enqueue(shape);
        return Unnamed(shape.Type);
    }

    private static string Unnamed(Type type) => $"<{type.AssemblyQualifiedName}>";

    private (bool IsInterface, string Text) Body(Shape shape)
    {
        var (type, isInput) = shape;
        if (type.IsEnum) return (false, Values(type, isInput));
        var info = Info(type, isInput);
        return info.PolymorphismOptions is { } options ? (false, Union(info, options, isInput)) : (true, Members(info, isInput, "\n"));
    }

    private static string Values(Type type, bool isInput)
    {
        var values = Enum.GetValues(type).Cast<object>().Select(value => JsonSerializer.SerializeToElement(value, Info(type, isInput))).ToList();
        var areTexts = values.All(value => value.ValueKind is JsonValueKind.String);
        // Several flags are one text.
        if (values.Count == 0 || type.IsDefined(typeof(FlagsAttribute), false)) return areTexts ? "string" : "number";
        return string.Join(" | ", values.Select(value => value.ValueKind is JsonValueKind.String ? Quote(value.GetString()!) : value.GetRawText()).Distinct());
    }

    /// <summary>One form for each derived type, with the property that tells them apart.</summary>
    private string Union(JsonTypeInfo info, JsonPolymorphismOptions options, bool isInput)
    {
        var forms = new List<string>();
        foreach (var derived in options.DerivedTypes)
        {
            var content = derived.DerivedType == info.Type ? Members(info, isInput, " ") : Text(derived.DerivedType, isInput, default);
            var value = derived.TypeDiscriminator is string text ? Quote(text) : $"{derived.TypeDiscriminator}";
            forms.Add(derived.TypeDiscriminator is null ? content : $"({{ {Key(options.TypeDiscriminatorPropertyName)}: {value} }} & {content})");
        }

        if (!info.Type.IsAbstract && options.DerivedTypes.All(derived => derived.DerivedType != info.Type)) forms.Add(Members(info, isInput, " "));
        return forms.Count == 0 ? "unknown" : string.Join(" | ", forms);
    }

    private string Members(JsonTypeInfo info, bool isInput, string separator)
    {
        var members = new List<string>();
        foreach (var property in info.Properties)
        {
            var ignored = Attribute<JsonIgnoreAttribute>(property.AttributeProvider)?.Condition;
            if (ignored is JsonIgnoreCondition.Always || (isInput ? !IsRead(property) : property.Get is null)) continue;
            if (property.IsExtensionData)
            {
                members.Add("[name: string]: unknown;");
                continue;
            }

            members.Add(Property(info, property, isInput, ignored));
        }

        var indent = separator == "\n" ? "  " : "";
        return members.Count == 0 ? "{}" : $"{{{separator}{string.Join(separator, members.Select(member => indent + member))}{separator}}}";
    }

    private string Property(JsonTypeInfo info, JsonPropertyInfo property, bool isInput, JsonIgnoreCondition? ignored)
    {
        var optional = isInput ? !property.IsRequired : property.ShouldSerialize is not null && ignored is not JsonIgnoreCondition.Never;
        var isNeverNull = isInput
            ? Attribute<RequiredAttribute>(property.AttributeProvider) is not null || Attribute<RequiredAttribute>(property.AssociatedParameter?.AttributeProvider) is not null
            : ignored is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;
        var open = TypeParameterUse.Of(property.AttributeProvider as MemberInfo);
        var canBeNull = !property.PropertyType.IsValueType && (open?.CanBeNull ?? (isInput ? property.AssociatedParameter?.IsNullable ?? property.IsSetNullable : property.IsGetNullable));
        var type = isNeverNull ? Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType : property.PropertyType;
        var text = HasOwnForm(property) ? "unknown" : Text(type, isInput, new Member(
            NullabilityOf(property.AttributeProvider), property.NumberHandling ?? info.NumberHandling ?? info.Options.NumberHandling, open));
        var mark = optional ? "?" : "";
        return $"{Key(property.Name)}{mark}: {(canBeNull && !isNeverNull ? OrNull(text) : text)};";
    }

    /// <summary>A property without a setter is skipped when the service reads it.</summary>
    private static bool IsRead(JsonPropertyInfo property) =>
        property.Set is not null || property.AssociatedParameter is not null || property.ObjectCreationHandling is JsonObjectCreationHandling.Populate;

    /// <summary>A converter on the property. The one for the names of an enum says what all enums do here.</summary>
    private static bool HasOwnForm(JsonPropertyInfo property) => property.CustomConverter?.GetType() is { } converter
        && converter != typeof(JsonStringEnumConverter) && !(converter.IsGenericType && converter.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>));

    private static JsonTypeInfo Info(Type type, bool isInput) => (isInput ? PortaqorJson.Strict : PortaqorJson.Plain).GetTypeInfo(type);

    private static T? Attribute<T>(ICustomAttributeProvider? provider) where T : Attribute => provider?.GetCustomAttributes(typeof(T), inherit: true).Cast<T>().FirstOrDefault();

    private NullabilityInfo? NullabilityOf(ICustomAttributeProvider? member) => member switch
    {
        PropertyInfo property => _nullability.Create(property),
        FieldInfo field => _nullability.Create(field),
        _ => null,
    };

    private static string Number(bool isInput, JsonNumberHandling handling)
    {
        if (!isInput && handling.HasFlag(JsonNumberHandling.WriteAsString)) return "string";
        if (isInput && handling.HasFlag(JsonNumberHandling.AllowReadingFromString)) return "number | string";
        return handling.HasFlag(JsonNumberHandling.AllowNamedFloatingPointLiterals) ? "number | 'NaN' | 'Infinity' | '-Infinity'" : "number";
    }

    private static string OrNull(string text) => text is "unknown" || text.EndsWith(" | null", StringComparison.Ordinal) ? text : $"{text} | null";

    /// <summary>
    /// A type has one name when pages send it as they receive it. Otherwise what they send ends in <c>Input</c>. Types with the same name get more of
    /// their full name in front, so a new type in one place does not rename those of another without need.
    /// </summary>
    private Dictionary<Shape, string> Names()
    {
        var different = DifferentInputs();
        var entries = _shapes.GroupBy(shape => (shape.Type, Suffix: shape.IsInput && different.Contains(shape.Type) ? "Input" : ""))
            .OrderBy(same => same.Key.Type.AssemblyQualifiedName, StringComparer.Ordinal).ThenBy(same => same.Key.Suffix, StringComparer.Ordinal)
            .Select(same => new Entity([.. same], [.. Segments(same.Key.Type)], same.Key.Suffix)).ToList();
        while (true)
        {
            var clashes = entries.GroupBy(entry => entry.Name, StringComparer.Ordinal).Where(same => same.Count() > 1 || Taken.Contains(same.Key)).SelectMany(same => same.Index()).ToList();
            if (clashes.Count == 0) break;
            foreach (var (place, entry) in clashes)
            {
                if (entry.Used < entry.Parts.Count) entry.Used++;
                else entry.Disambiguator += place + 1;
            }
        }

        return entries.SelectMany(entry => entry.Shapes.Select(shape => (shape, entry.Name))).ToDictionary(pair => pair.shape, pair => pair.Name);
    }

    private HashSet<Type> DifferentInputs()
    {
        var bodies = _shapes.ToDictionary(shape => shape, shape => Body(shape).Text);
        var different = _shapes.Where(shape => shape.IsInput && bodies.TryGetValue(shape with { IsInput = false }, out var output) && output != bodies[shape])
            .Select(shape => shape.Type).ToHashSet();
        // Whoever holds such a type is different too. Until now the types have their .NET names in the bodies.
        for (var before = -1; before != different.Count;)
        {
            before = different.Count;
            foreach (var shape in _shapes.Where(shape => shape.IsInput && bodies.ContainsKey(shape with { IsInput = false })
                && different.Any(type => bodies[shape].Contains(Unnamed(type), StringComparison.Ordinal))))
                different.Add(shape.Type);
        }

        return different;
    }

    /// <summary>The namespace, the types around it and its own name.</summary>
    private static IEnumerable<string> Segments(Type type)
    {
        if (type.DeclaringType is { } outer)
        {
            foreach (var segment in Segments(outer)) yield return segment;
        }
        else
        {
            foreach (var segment in (type.Namespace ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries)) yield return segment;
        }

        yield return Friendly(type);
    }

    private static string Friendly(Type type)
    {
        if (type.IsArray) return $"{Friendly(type.GetElementType()!)}List";
        var name = type.Name.Split('`')[0];
        var arguments = type.IsGenericTypeDefinition ? [] : type.GetGenericArguments();
        return NoLetter().Replace(arguments.Length == 0 ? name : $"{name}Of{string.Join("And", arguments.Select(Friendly))}", "_");
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NoLetter();

    /// <summary>What gets one declaration.</summary>
    private sealed class Entity(IReadOnlyList<Shape> shapes, IReadOnlyList<string> segments, string suffix)
    {
        public IReadOnlyList<Shape> Shapes { get; } = shapes;

        public IReadOnlyList<string> Parts { get; } = segments;

        /// <summary>Parts in the name, from the end.</summary>
        public int Used { get; set; } = 1;

        public int Disambiguator { get; set; }

        public string Name => $"{string.Concat(Parts.Skip(Parts.Count - Used))}{suffix}{(Disambiguator == 0 ? "" : $"{Disambiguator}")}";
    }
}
