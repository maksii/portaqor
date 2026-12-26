using System.Text.Json;
using System.Text.Json.Serialization;
using Portaqor.Definitions;

namespace Portaqor.Traverse;

/// <summary>What a job keeps from the call that started it, in the column <c>context</c>.</summary>
/// <param name="Information">Additional information of the page.</param>
/// <param name="EventId">Of an incoming event.</param>
internal sealed record StoredContext(
    IReadOnlyDictionary<string, string> Information, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EventId = null)
{
    public static StoredContext Empty { get; } = new(new Dictionary<string, string>());

    public byte[] Write() => NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(this, PortaqorJson.Plain));

    public static StoredContext Read(byte[] json) => JsonSerializer.Deserialize<StoredContext>(json, PortaqorJson.Plain) is { Information: not null } context
        ? context
        : Empty;
}
