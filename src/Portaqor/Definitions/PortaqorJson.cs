using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Portaqor.Definitions;

/// <summary>The three ways in which consumer types are read and written. All of them use camelCase names and enum names.</summary>
internal static class PortaqorJson
{
    /// <summary>Input of a page: unknown, repeated, missing and null values are refused.</summary>
    public static JsonSerializerOptions Strict { get; } = Create(new JsonSerializerOptions(JsonSerializerOptions.Strict));

    /// <summary>Bodies of other systems and stored input: unknown fields are ignored, everything else is as strict.</summary>
    public static JsonSerializerOptions Lenient { get; } = Create(
        new JsonSerializerOptions(JsonSerializerOptions.Strict) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip });

    /// <summary>
    /// What Portaqor writes, and step results read back. A null where the type promises none is no reason to fail: the work has
    /// been done by then.
    /// </summary>
    public static JsonSerializerOptions Plain { get; } = Create(new JsonSerializerOptions());

    private static JsonSerializerOptions Create(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.MaxDepth = 32;
        options.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        options.MakeReadOnly();
        return options;
    }
}
