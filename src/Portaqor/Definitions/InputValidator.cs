using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Portaqor.Pipeline;

namespace Portaqor.Definitions;

/// <summary>
/// Checks data annotations on properties and constructor parameters, <see cref="IValidatableObject"/>, nested types and
/// collections. The attributes are collected once; a call only runs them. An empty GUID is refused everywhere, because a page uses
/// GUIDs only as IDs. So is null as an entry of a list whose type does not allow it: the serializer checks that only for fields.
/// </summary>
internal sealed class InputValidator
{
    private const int MaxErrors = 20;

    private readonly Node _root;

    public InputValidator(JsonTypeInfo type)
    {
        var nodes = new Dictionary<Type, Node>();
        _root = Build(type, nodes, new NullabilityInfoContext());
        HasId = nodes.Values.Any(node => node.IsId);
    }

    public bool HasId { get; }

    /// <summary>Throws <see cref="PortaqorException"/> with <see cref="ErrorCode.Invalid"/> and the messages for each field.</summary>
    public void Validate(object input, IServiceProvider services)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Check(_root, input, "", [], services, errors);
        if (errors.Count > 0) throw PortaqorException.InvalidFields(errors.ToDictionary(error => error.Key, error => error.Value.ToArray()));
    }

    private static Node Build(JsonTypeInfo type, Dictionary<Type, Node> known, NullabilityInfoContext nullability)
    {
        // A filled int? is an int. The serializer knows the type inside as an "element", as if it were a list.
        if (Nullable.GetUnderlyingType(type.Type) is { } value) return Build(type.Options.GetTypeInfo(value), known, nullability);
        if (known.TryGetValue(type.Type, out var existing)) return existing;
        var node = new Node { IsId = type.Type == typeof(Guid) };
        known.Add(type.Type, node);
        if (type.Kind is JsonTypeInfoKind.Object)
        {
            node.Attributes = Attributes(type.Type);
            node.Validatable = type.Type.IsAssignableTo(typeof(IValidatableObject));
            node.Members =
            [
                .. from property in type.Properties
                   where property.Get is not null
                   select new Member(
                       property.Name,
                       (property.AttributeProvider as MemberInfo)?.Name ?? property.Name,
                       property.Get!,
                       [.. Attributes(property.AttributeProvider), .. Attributes(Parameter(type, property))],
                       Build(type.Options.GetTypeInfo(property.PropertyType), known, nullability),
                       NullableEntries(property.AttributeProvider, nullability)),
            ];
        }
        else if (InputContract.Element(type) is { } element)
        {
            node.Element = Build(element, known, nullability);
            node.IsDictionary = type.Kind is JsonTypeInfoKind.Dictionary;
            node.HasNullableValues = Nullable.GetUnderlyingType(element.Type) is not null;
        }

        return node;
    }

    private static ValidationAttribute[] Attributes(ICustomAttributeProvider? provider) =>
        provider is null ? [] : [.. provider.GetCustomAttributes(typeof(ValidationAttribute), inherit: true).Cast<ValidationAttribute>().OrderBy(attribute => attribute is RequiredAttribute ? 0 : 1)];

    /// <summary>
    /// The parameter of a record that made this property. The serializer does not name it for a record struct, which it makes without parameters, and rules
    /// there would be ignored.
    /// </summary>
    private static ICustomAttributeProvider? Parameter(JsonTypeInfo type, JsonPropertyInfo property) => property.AssociatedParameter?.AttributeProvider
        ?? type.Type.GetConstructors().SelectMany(constructor => constructor.GetParameters()).FirstOrDefault(parameter => parameter.Name == (property.AttributeProvider as MemberInfo)?.Name);

    /// <summary>For each level of lists in the type of a member: whether an entry can be null. Shorter when nobody knows.</summary>
    private static bool[] NullableEntries(ICustomAttributeProvider? member, NullabilityInfoContext nullability)
    {
        var info = member switch { PropertyInfo property => nullability.Create(property), FieldInfo field => nullability.Create(field), _ => null };
        var levels = new List<bool>();
        while ((info = info?.ElementType ?? info?.GenericTypeArguments.LastOrDefault()) is not null) levels.Add(info.ReadState is not NullabilityState.NotNull);
        return [.. levels];
    }

    private static void Check(Node node, object? value, string path, ReadOnlySpan<bool> nullable, IServiceProvider services, Dictionary<string, List<string>> errors)
    {
        if (value is null || errors.Count >= MaxErrors) return;
        if (node.IsId && value is Guid id && id == Guid.Empty) Add(errors, path, "This ID is empty.");
        if (node.Element is not null)
        {
            if (node.IsDictionary)
            {
                foreach (DictionaryEntry entry in (IDictionary)value)
                {
                    CheckEntry(node, entry.Value, InputContract.Join(path, $"{entry.Key}"), nullable, services, errors);
                    if (errors.Count >= MaxErrors) return;
                }
            }
            else
            {
                var index = 0;
                foreach (var item in (IEnumerable)value)
                {
                    CheckEntry(node, item, $"{path}[{index++}]", nullable, services, errors);
                    if (errors.Count >= MaxErrors) return;
                }
            }
        }

        if (node.Members.Length == 0 && !node.Validatable && node.Attributes.Length == 0) return;
        var before = errors.Count;
        foreach (var member in node.Members)
        {
            var content = member.Get(value);
            var field = InputContract.Join(path, member.Name);
            if (member.Attributes.Length > 0)
                Run(member.Attributes, content, new ValidationContext(value, member.Name, services, null) { MemberName = member.ClrName }, field, errors);
            Check(member.Type, content, field, member.NullableEntries, services, errors);
            if (errors.Count >= MaxErrors) return;
        }

        // Like ASP.NET Core: rules about the whole object run only when its fields are valid.
        if (errors.Count > before || (!node.Validatable && node.Attributes.Length == 0)) return;
        var context = new ValidationContext(value, path.Length == 0 ? "input" : path, services, null);
        Run(node.Attributes, value, context, path.Length == 0 ? "$" : path, errors);
        if (node.Validatable && errors.Count == before)
        {
            foreach (var result in ((IValidatableObject)value).Validate(context))
            {
                AddResult(node, result, path, errors);
                if (errors.Count >= MaxErrors) return;
            }
        }
    }

    private static void CheckEntry(Node list, object? value, string path, ReadOnlySpan<bool> nullable, IServiceProvider services, Dictionary<string, List<string>> errors)
    {
        if (value is not null) Check(list.Element!, value, path, nullable.IsEmpty ? nullable : nullable[1..], services, errors);
        else if (errors.Count < MaxErrors && (nullable.IsEmpty ? !list.HasNullableValues : !nullable[0])) Add(errors, path, "This entry cannot be null.");
    }

    private static void Run(
        ValidationAttribute[] attributes, object? value, ValidationContext context, string field, Dictionary<string, List<string>> errors)
    {
        foreach (var attribute in attributes)
        {
            if (attribute.GetValidationResult(value, context) is not { } result) continue;
            Add(errors, field, result.ErrorMessage);
            if (attribute is RequiredAttribute) return;
        }
    }

    private static void AddResult(Node node, ValidationResult? result, string path, Dictionary<string, List<string>> errors)
    {
        if (result == ValidationResult.Success) return;
        var names = result!.MemberNames.DefaultIfEmpty("");
        foreach (var name in names)
        {
            var field = node.Members.FirstOrDefault(member => member.ClrName == name)?.Name ?? name;
            Add(errors, field.Length == 0 ? (path.Length == 0 ? "$" : path) : InputContract.Join(path, field), result.ErrorMessage);
            if (errors.Count >= MaxErrors) return;
        }
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string? message)
    {
        if (!errors.TryGetValue(field, out var messages)) errors.Add(field, messages = []);
        if (messages.Count < ErrorMapper.MostMessages) messages.Add(message ?? "This value is not valid.");
    }

    private sealed class Node
    {
        public bool IsId { get; init; }

        public bool IsDictionary { get; set; }

        /// <summary>The entries of this list are of a type such as <c>int?</c>.</summary>
        public bool HasNullableValues { get; set; }

        public bool Validatable { get; set; }

        public ValidationAttribute[] Attributes { get; set; } = [];

        public Member[] Members { get; set; } = [];

        public Node? Element { get; set; }
    }

    private sealed record Member(string Name, string ClrName, Func<object, object?> Get, ValidationAttribute[] Attributes, Node Type, bool[] NullableEntries);
}
