using Portaqor.TestKit;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Portaqor.Tests;

/// <summary>
/// The public members of the packages are written down in <c>PublicApi.txt</c>, so a change is always seen in a review. To accept a change, copy
/// the file that the failed test names.
/// </summary>
public sealed class PublicApiTests
{
    private static readonly NullabilityInfoContext Nullability = new();

    [Fact]
    public void The_public_api_is_the_recorded_one()
    {
        var actual = Describe(typeof(Rule).Assembly) + Describe(typeof(Portaqor.Admin.AdminExtensions).Assembly) + Describe(typeof(PortaqorTestHost).Assembly);
        var recorded = Path.Combine(Path.GetDirectoryName(SourceFile())!, "PublicApi.txt");
        var expected = File.Exists(recorded) ? File.ReadAllText(recorded).ReplaceLineEndings("\n") : "";
        if (expected == actual) return;
        var received = Path.Combine(AppContext.BaseDirectory, "PublicApi.received.txt");
        File.WriteAllText(received, actual);
        Assert.Fail($"The public API changed. Compare {recorded} with {received}.");
    }

    private static string Describe(Assembly assembly)
    {
        var text = new StringBuilder();
        foreach (var type in assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            text.Append(type.IsInterface ? "interface " : type.IsEnum ? "enum " : type.IsValueType ? "struct " : type.IsAbstract && type.IsSealed ? "static class "
                : type.IsAbstract ? "abstract class " : type.IsSealed ? "sealed class " : "class ").Append(type.Namespace).Append('.').Append(Name(type)).Append(Bases(type)).Append('\n');
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var members = type.GetMembers(All).Where(IsVisible).Where(member => member.GetCustomAttribute<CompilerGeneratedAttribute>() is null || member is PropertyInfo).Select(Member);
            foreach (var member in members.Order(StringComparer.Ordinal)) text.Append("    ").Append(member).Append('\n');
        }

        return text.ToString();
    }

    private static bool IsVisible(MemberInfo member) => member switch
    {
        MethodInfo method => IsVisible(method) && !method.IsSpecialName,
        MethodBase method => IsVisible(method),
        PropertyInfo property => property.GetAccessors(nonPublic: true).Any(IsVisible) && property.Name != "EqualityContract",
        FieldInfo field => field.IsPublic && !field.IsSpecialName,
        _ => false,
    };

    private static bool IsVisible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static string Member(MemberInfo member) => member switch
    {
        ConstructorInfo constructor => $"new({Parameters(constructor)})",
        MethodInfo method => $"{Modifier(method)}{Type(Nullability.Create(method.ReturnParameter))} {method.Name}{Generic(method.GetGenericArguments())}({Parameters(method)})",
        PropertyInfo property => $"{Modifier(property.GetMethod!)}{Type(Nullability.Create(property))} {property.Name} {{ get;{(property.SetMethod is { } set && IsVisible(set) ? IsInit(set) ? " init;" : " set;" : "")} }}",
        FieldInfo { IsLiteral: true, DeclaringType.IsEnum: true } field => $"{field.Name} = {Convert.ToInt64(field.GetRawConstantValue(), null)}",
        FieldInfo field => $"{Type(Nullability.Create(field))} {field.Name}",
        _ => member.ToString()!,
    };

    /// <summary>Base class and interfaces that every consumer can see.</summary>
    private static string Bases(Type type)
    {
        if (type.IsEnum) return "";
        List<string> bases = [.. type.GetInterfaces().Where(item => item.IsVisible).Select(Name).Order(StringComparer.Ordinal)];
        if (type.BaseType is { } parent && parent != typeof(object) && parent != typeof(ValueType)) bases.Insert(0, Name(parent));
        return bases.Count == 0 ? "" : $" : {string.Join(", ", bases)}";
    }

    private static bool IsInit(MethodInfo setter) => setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));

    private static string Modifier(MethodBase method) => method.IsStatic ? "static " : method.IsAbstract ? "abstract " : method.IsVirtual && !method.IsFinal ? "virtual " : "";

    private static string Parameters(MethodBase method) => string.Join(", ", method.GetParameters().Select(parameter =>
        $"{Type(Nullability.Create(parameter))} {parameter.Name}{(parameter.HasDefaultValue ? FormattableString.Invariant($" = {parameter.DefaultValue ?? "null"}") : "")}"));

    private static string Type(NullabilityInfo info)
    {
        var name = info.Type.IsArray ? $"{Type(info.ElementType!)}[]"
            : info.Type.IsGenericType && Nullable.GetUnderlyingType(info.Type) is null ? $"{info.Type.Name.Split('`')[0]}<{string.Join(", ", info.GenericTypeArguments.Select(Type))}>"
            : Name(info.Type);
        return !info.Type.IsValueType && info.ReadState is NullabilityState.Nullable ? $"{name}?" : name;
    }

    private static string Name(Type type) => Nullable.GetUnderlyingType(type) is { } value ? $"{Name(value)}?" : type.Name.Split('`')[0] + (type.IsGenericType ? Generic(type.GetGenericArguments()) : "");

    private static string Generic(Type[] arguments) => arguments.Length == 0 ? "" : $"<{string.Join(", ", arguments.Select(Name))}>";

    private static string SourceFile([CallerFilePath] string path = "") => path;
}
