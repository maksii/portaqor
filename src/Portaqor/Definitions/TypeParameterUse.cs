using System.Reflection;

namespace Portaqor.Definitions;

/// <summary>
/// One place in the type of a member of a generic type, such as the entries of <c>IReadOnlyList&lt;T&gt;</c> in <see cref="Page{T}"/>. For <c>T</c>
/// <see cref="NullabilityInfoContext"/> always answers that it can be null, because somebody could write <c>Page&lt;string?&gt;</c>. This tells <c>T</c>
/// and <c>T?</c> apart with the bytes that the compiler stores.
/// </summary>
internal sealed class TypeParameterUse
{
    private const string Namespace = "System.Runtime.CompilerServices";
    private const byte Annotated = 2;

    private readonly Type _type;
    private readonly byte[] _flags;
    private readonly int _place;

    private TypeParameterUse(Type type, byte[] flags, int place) => (_type, _flags, _place) = (type, flags, place);

    /// <summary>Null when this place is no type parameter.</summary>
    public bool? CanBeNull => !_type.IsGenericParameter ? null : _flags.Length == 1 ? _flags[0] == Annotated : _place < _flags.Length && _flags[_place] == Annotated;

    /// <summary>Null for a member of a type that is not generic.</summary>
    public static TypeParameterUse? Of(MemberInfo? member)
    {
        if (member?.DeclaringType is not { IsConstructedGenericType: true } declaring) return null;
        var open = declaring.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(member);
        var type = open switch { PropertyInfo property => property.PropertyType, FieldInfo field => field.FieldType, _ => null };
        return type is null ? null : new TypeParameterUse(type, Flags(open), 0);
    }

    /// <summary>The entries of a list, or the values of a dictionary.</summary>
    public TypeParameterUse? Entry()
    {
        if (_type.IsArray) return new TypeParameterUse(_type.GetElementType()!, _flags, _place + 1);
        if (!_type.IsGenericType) return null;
        var arguments = _type.GetGenericArguments();
        return new TypeParameterUse(arguments[^1], _flags, _place + 1 + arguments[..^1].Sum(Bytes));
    }

    /// <summary>How many bytes the compiler writes for a type: one for each part, but none for a value type that is not generic.</summary>
    private static int Bytes(Type type) =>
        type.IsArray ? 1 + Bytes(type.GetElementType()!)
        : type.IsGenericType ? (Nullable.GetUnderlyingType(type) is null ? 1 : 0) + type.GetGenericArguments().Sum(Bytes)
        : type.IsValueType && !type.IsGenericParameter ? 0 : 1;

    /// <summary>One byte stands for all when they are equal. Without any on the member, that of the type around it counts.</summary>
    private static byte[] Flags(MemberInfo member)
    {
        if (Read(member, "NullableAttribute") is { } own) return own;
        for (var type = member.DeclaringType; type is not null; type = type.DeclaringType)
            if (Read(type, "NullableContextAttribute") is { } around) return around;
        return [0];
    }

    private static byte[]? Read(MemberInfo member, string attribute)
    {
        var found = member.GetCustomAttributesData().FirstOrDefault(data => data.AttributeType.Name == attribute && data.AttributeType.Namespace == Namespace);
        return found?.ConstructorArguments[0].Value switch
        {
            byte one => [one],
            IReadOnlyCollection<CustomAttributeTypedArgument> several => [.. several.Select(argument => (byte)argument.Value!)],
            _ => null,
        };
    }
}
