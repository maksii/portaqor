namespace Portaqor.Echo;

/// <summary>A private message kept separately from the short-lived stream. Empty audiences address all authorized contacts.</summary>
internal sealed record Notification(
    string Type, byte[] Payload, string? Scope = null, string? Key = null, string[]? Roles = null, Guid[]? Contacts = null, Guid? Exclude = null);

/// <summary>One message registration, optionally at a specific authorized scope.</summary>
internal sealed record NoticeFilter(string Type, string? Scope = null, string? Key = null);

/// <summary>The delivery ID stays stable across retries. Only the current lease may settle this attempt.</summary>
internal sealed record ClaimedNotice(Guid DeliveryId, Guid Lease, string Type, string? Scope, string? Key, byte[] Payload);
