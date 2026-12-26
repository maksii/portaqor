using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Portaqor.Definitions;

/// <summary>A type that Portaqor sends or stores as JSON. Built once at startup, safe for concurrent use.</summary>
internal sealed class OutputContract
{
    private readonly JsonTypeInfo? _type;

    /// <summary>Throws when System.Text.Json cannot write the type.</summary>
    public OutputContract(Type type)
    {
        Type = type;
        // A file is sent as it is.
        _type = type == typeof(OutgoingFile) ? null : PortaqorJson.Plain.GetTypeInfo(type);
    }

    public Type Type { get; }

    /// <summary>The value as UTF-8 JSON without U+0000. A result of <see cref="None"/> is <c>{}</c>.</summary>
    public byte[] Write(object? value) => NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(
        value, _type ?? throw new InvalidOperationException("A file is not written as JSON.")));
}
