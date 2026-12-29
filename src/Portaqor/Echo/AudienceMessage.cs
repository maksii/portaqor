using System.Text.Json;
using Portaqor.Definitions;

namespace Portaqor.Echo;

/// <summary>Shared by queued frames so a second check at write time never needs a second copy of the message body.</summary>
internal sealed record AudienceRecipients(string Topic, HashSet<string> Roles, HashSet<Guid> Contacts)
{
    public bool Includes(LiveStream stream)
    {
        if (stream.Receiver.Originator.ContactId is not { } id || stream.AudienceRoles is not { } roles) return false;
        if (Contacts.Contains(id)) return true;
        if (Roles.Count == 0) return false;
        foreach (var role in roles)
            if (Roles.Contains(role)) return true;
        return false;
    }
}

/// <summary>One stored event. Only Data goes to the page. A malformed envelope must never turn into a broadcast.</summary>
internal sealed record AudienceMessage(AudienceRecipients Recipients, JsonElement Data)
{
    private sealed record Envelope(HashSet<string> Roles, HashSet<Guid> Contacts, JsonElement Data);

    private static readonly JsonSerializerOptions EnvelopeJson = new(PortaqorJson.Plain) { MaxDepth = PortaqorJson.Plain.MaxDepth + 1 };

    public static byte[] Write(LiveAudience audience, byte[] content) =>
        JsonSerializer.SerializeToUtf8Bytes(new { audience.Roles, audience.Contacts, Data = JsonElement.Parse(content) }, EnvelopeJson);

    public static AudienceMessage? Read(string topic, byte[] payload)
    {
        try
        {
            var message = JsonSerializer.Deserialize<Envelope>(payload, EnvelopeJson);
            return message is { Roles: not null, Contacts: not null, Data.ValueKind: not JsonValueKind.Undefined }
                ? new AudienceMessage(new AudienceRecipients(topic, message.Roles, message.Contacts), message.Data) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
