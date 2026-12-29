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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScheduleRun? Schedule { get; init; }

    /// <summary>The Public setting for a contact's job. Older jobs do not record it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublicStart { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventJob { get; init; }

    /// <summary>The sites authorized when this work was queued. Older jobs have no snapshot.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Sites { get; init; }

    /// <summary>A scheduled job has passed its start rule. Direct runs have no caller to check it before queuing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScheduleStarted { get; init; }

    /// <summary>A child inherits the originator but does not count as its own schedule occurrence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScheduleChild { get; init; }

    /// <summary>Upper bound at submission. Null keeps the original event format and 1024-byte cap.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LiveProgressBytes { get; init; }

    public static StoredContext Empty { get; } = new(new Dictionary<string, string>());

    public byte[] Write() => NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(this, PortaqorJson.Plain));

    public static StoredContext Read(byte[] json) => JsonSerializer.Deserialize<StoredContext>(json, PortaqorJson.Plain) is { Information: not null } context
        ? context
        : Empty;
}
