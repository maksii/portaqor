using Portaqor.Calls;
using Portaqor.Definitions;

namespace Portaqor.Echo;

internal enum MessageRoute { Scope, Others, Self, Audience, Contact, Broadcast }

/// <summary>One send may reach several sites. Withdrawal belongs to the originating site and caller, never the recipient.</summary>
internal sealed record MessageStamp(Guid? Id, string? Origin, string? Sender, TimeSpan? Lifetime);

/// <summary>The same registration, routing and content checks in the host and the test double.</summary>
internal abstract class MessageSender(CallState call, Registrations registrations, CallScopes scopes) : ILive
{
    protected CallState Call => call;

    protected CallScopes Scopes => scopes;

    public IConversationControl Conversations
    {
        get => field ?? throw new NotSupportedException("No conversation control was registered.");
        init;
    }

    public required ILivePresence Presence { get; init; }

    public abstract Task ChangedAsync(string scope, ScopeKey key, CancellationToken cancellationToken);

    public Task SendAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Scope, scope, key, null, null, message, cancellationToken);

    public Task<Guid> SendAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Scope, scope, key, null, null, message, cancellationToken);

    public Task SendAsync<TMessage>(LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Audience, null, default, audience, null, message, cancellationToken);

    public Task<Guid> SendAsync<TMessage>(string name, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Audience, null, default, audience, null, message, cancellationToken);

    public Task SendAsync<TMessage>(string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Audience, scope ?? throw new ArgumentNullException(nameof(scope)), key, audience, null, message, cancellationToken);

    public Task<Guid> SendAsync<TMessage>(string name, string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Audience, scope ?? throw new ArgumentNullException(nameof(scope)), key, audience, null, message, cancellationToken);

    public Task SendToOthersAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Others, scope, key, null, null, message, cancellationToken);

    public Task<Guid> SendToOthersAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Others, scope, key, null, null, message, cancellationToken);

    public Task SendToSelfAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Self, scope, key, null, null, message, cancellationToken);

    public Task<Guid> SendToSelfAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Self, scope, key, null, null, message, cancellationToken);

    public Task BroadcastAsync<TMessage>(TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Broadcast, null, default, null, null, message, cancellationToken);

    public Task<Guid> BroadcastAsync<TMessage>(string name, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Broadcast, null, default, null, null, message, cancellationToken);

    public Task SendToContactAsync<TMessage>(Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(null, MessageRoute.Contact, null, default, null, contactId, message, cancellationToken);

    public Task<Guid> SendToContactAsync<TMessage>(string name, Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAsync(Named(name), MessageRoute.Contact, null, default, null, contactId, message, cancellationToken);

    public Task WithdrawAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        if (Sender is null) throw new PortaqorException(ErrorCode.Denied, "Only an identified sender can withdraw messages.");
        call.Effects.ThrowIfReadOnly("message");
        return RemoveAsync(messageId, cancellationToken);
    }

    protected abstract Task RemoveAsync(Guid messageId, CancellationToken cancellationToken);

    protected abstract Task DeliverAsync(Outgoing message, CancellationToken cancellationToken);

    protected abstract Task AllowAsync(ScopeDefinition scope, ScopeKey key, CancellationToken cancellationToken);

    private string? Sender => call.Originator switch
    {
        { Kind: OriginatorKind.Contact, ContactId: { } id } when id != Guid.Empty => OriginatorText.Of(call),
        { Kind: OriginatorKind.System or OriginatorKind.Schedule, Name.Length: > 0 } => OriginatorText.Of(call),
        _ => null,
    };

    private static string Named(string name) => name ?? throw new ArgumentNullException(nameof(name));

    private MessageDefinition Find(string? name, Type type)
    {
        if (name is null)
        {
            if (!registrations.MessagesByType.TryGetValue(type, out var inferred))
                throw new InvalidOperationException($"{type.Name} is not registered as a message.");
            return inferred ?? throw new InvalidOperationException($"{type.Name} has several registrations. Name the message when sending it.");
        }

        if (!registrations.Messages.TryGetValue(name, out var known) || known.Content.Type != type)
            throw new InvalidOperationException($"'{name}' is not registered as a message of type {type.Name}.");
        return known;
    }

    private void CheckRoute(MessageRoute route, string? scope, LiveAudience? audience, Guid? contactId)
    {
        if (route is MessageRoute.Others or MessageRoute.Self
            && (call.Originator is not { Kind: OriginatorKind.Contact, ContactId: { } sender } || sender == Guid.Empty))
            throw new InvalidOperationException("Only a contact can restrict a scoped message by sender.");
        if (route is MessageRoute.Broadcast or MessageRoute.Audience && call.IsPublic)
            throw new PortaqorException(ErrorCode.Denied, "Visitors cannot broadcast or target an audience.");
        if (route == MessageRoute.Contact) ArgumentOutOfRangeException.ThrowIfEqual(contactId!.Value, Guid.Empty, nameof(contactId));
        if (route == MessageRoute.Audience) ArgumentNullException.ThrowIfNull(audience);
        if (route is MessageRoute.Scope or MessageRoute.Others or MessageRoute.Self) ArgumentNullException.ThrowIfNull(scope);
    }

    private async Task<Guid> SendAsync<TMessage>(
        string? name, MessageRoute route, string? scope, ScopeKey key, LiveAudience? audience, Guid? contactId, TMessage message, CancellationToken cancellationToken)
        where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(message);
        CheckRoute(route, scope, audience, contactId);
        call.Effects.ThrowIfReadOnly("message");

        var type = Find(name, typeof(TMessage));
        if (type.IsBroadcast != (route == MessageRoute.Broadcast) || (scope is null ? type.Scopes.Count > 0 : !type.Scopes.Contains(scope)))
            throw new InvalidOperationException($"The registration of '{type.Name}' does not allow this destination.");
        if (type.NamedRecipientsOnly && route is not (MessageRoute.Contact or MessageRoute.Self)
            && audience is not { Roles.Count: 0, Contacts.Count: > 0 })
            throw new InvalidOperationException($"The registration of '{type.Name}' requires explicit contact IDs.");
        var definition = scope is null ? null : scopes.Find(scope);
        if (definition is not null)
        {
            CallScopes.CheckKey(definition, key);
            await AllowAsync(definition, key, cancellationToken);
        }

        var payload = type.Content.Write(message);
        var content = EventPublisher.Limited(audience is null ? payload : AudienceMessage.Write(audience, payload), type.Name);
        // A shorter lifetime also needs an ID for the last check before writing a queued frame.
        var stamp = name is null && type.Lifetime is null
            ? new MessageStamp(null, null, null, null)
            : new MessageStamp(Guid.NewGuid(), call.Site.Name, Sender, type.Lifetime);
        await DeliverAsync(new Outgoing(type, route, definition, key, audience, contactId, payload, content, stamp), cancellationToken);
        return stamp.Id ?? Guid.Empty;
    }

    protected sealed record Outgoing(
        MessageDefinition Type, MessageRoute Route, ScopeDefinition? Scope, ScopeKey Key, LiveAudience? Audience, Guid? ContactId,
        byte[] Payload, byte[] Content, MessageStamp Stamp);
}
