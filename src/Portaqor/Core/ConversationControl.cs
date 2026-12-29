namespace Portaqor;

/// <summary>Server actions on the primary site of a handler. The scope rule and the current conversation options apply.</summary>
public interface IConversationControl
{
    /// <summary>End one conversation by ID, or all conversations on the key with a null ID. A missing ID is harmless.</summary>
    Task EndAsync(string scope, ScopeKey key, Guid? id, CancellationToken cancellationToken);

    /// <summary>Map participating visits, including readers who left, to contact IDs. Requires ResolveParticipants on the room.</summary>
    Task<IReadOnlyDictionary<Guid, Guid>> ParticipantsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken);

    /// <summary>Map the viewer references of authors to contact IDs, including departed authors. Empty after the room ends.</summary>
    Task<IReadOnlyDictionary<Guid, Guid>> AuthorsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken);
}

/// <summary>Server-only opening decision. Recipients are contact IDs including the starter, or empty for a public room.</summary>
public sealed record ConversationOpening(ConversationAddress Address, Guid ContactId, Guid Viewer, IReadOnlyList<Guid> Recipients, ConversationClosure? Previous);

/// <summary>Most recent end in the configured memory window. Only a participant end identifies a viewer and contact.</summary>
public sealed record ConversationClosure(Guid Id, ConversationChangeKind Kind, DateTimeOffset At, Guid? Viewer, Guid? ContactId);

/// <summary>Server-only event. Viewer is a visit reference for open, leave and participant end. The event number is stable across retries.</summary>
public sealed record ConversationChange(long Number, ConversationAddress Address, Guid Id, ConversationChangeKind Kind, DateTimeOffset At, Guid? Viewer);

/// <summary>What happened to the conversation.</summary>
public enum ConversationChangeKind
{
    /// <summary>A new conversation was committed.</summary>
    Opened,
    /// <summary>A participant's last lease expired.</summary>
    Left,
    /// <summary>A participant ended it.</summary>
    Ended,
    /// <summary>The idle interval passed.</summary>
    Idle,
    /// <summary>Too few participants remained.</summary>
    Empty,
    /// <summary>A server handler ended it.</summary>
    Server,
    /// <summary>Contact erasure ended it.</summary>
    Erased,
}
