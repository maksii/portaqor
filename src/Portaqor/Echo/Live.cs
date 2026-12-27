using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Storage;

namespace Portaqor.Echo;

/// <inheritdoc cref="ILive"/>
internal sealed class Live(CallState call, Registrations registrations, CallScopes scopes, IEventPublisher events) : ILive
{
    public required ILivePresence Presence { get; init; }

    /// <summary>Only a hint without data, and pages are checked when they receive it. So the key needs no question here.</summary>
    public Task ChangedAsync(string scope, ScopeKey key, CancellationToken cancellationToken)
    {
        var definition = scopes.Find(scope);
        CallScopes.CheckKey(definition, key);
        return SaveAsync(definition, key, PageEventKind.Changed, definition.Name, null, cancellationToken);
    }

    public Task SendAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(scope, key, message, PageEventKind.Message, cancellationToken);

    public Task SendAsync<TMessage>(LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAudienceAsync(null, default, audience, message, cancellationToken);

    public Task SendAsync<TMessage>(string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendAudienceAsync(scopes.Find(scope), key, audience, message, cancellationToken);

    private async Task SendAudienceAsync<TMessage>(
        ScopeDefinition? scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(audience);
        ArgumentNullException.ThrowIfNull(message);
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot target an audience.");
        call.Effects.ThrowIfReadOnly("message");
        var type = Find(typeof(TMessage));
        if (type.IsBroadcast || (scope is null ? type.Scopes.Count > 0 : !type.Scopes.Contains(scope.Name)))
            throw new InvalidOperationException($"The registration of '{type.Name}' does not allow this audience.");
        if (scope is not null)
        {
            CallScopes.CheckKey(scope, key);
            await scopes.AllowAsync(scope, key, cancellationToken);
        }

        var sites = scope is null ? call.Sites : scopes.Sites(scope);
        var content = AudienceMessage.Write(audience, type.Content.Write(message));
        await call.SaveAsync("message", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            // Even a shared scope cannot share its contact IDs or the meaning of its web role names.
            foreach (var site in sites)
                events.Add(work, new PageEvent(site, Topics.Audience(site, scope?.Name, key), PageEventKind.Audience, type.Name, call.Originator.ContactId, content));
        }
    }

    public Task SendToOthersAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(scope, key, message, PageEventKind.Others, cancellationToken);

    public Task SendToSelfAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        SendScopedAsync(scope, key, message, PageEventKind.Self, cancellationToken);

    private async Task SendScopedAsync<TMessage>(string scope, ScopeKey key, TMessage message, PageEventKind kind, CancellationToken cancellationToken) where TMessage : class
    {
        if (kind is PageEventKind.Others or PageEventKind.Self && call.Originator is not { Kind: OriginatorKind.Contact, ContactId: not null })
            throw new InvalidOperationException("Only a contact can restrict a scoped message by sender.");
        ArgumentNullException.ThrowIfNull(message);
        call.Effects.ThrowIfReadOnly("message");
        var definition = scopes.Find(scope);
        CallScopes.CheckKey(definition, key);
        var type = Find(typeof(TMessage));
        if (!type.Scopes.Contains(scope)) throw new InvalidOperationException($"The message '{type.Name}' is not registered for the scope '{scope}'.");
        await scopes.AllowAsync(definition, key, cancellationToken);
        await SaveAsync(definition, key, kind, type.Name, type.Content.Write(message), cancellationToken);
    }

    public Task BroadcastAsync<TMessage>(TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(message);
        if (call.IsPublic) throw new PortaqorException(ErrorCode.Denied, "Visitors cannot broadcast.");
        var type = Find(typeof(TMessage));
        if (!type.IsBroadcast) throw new InvalidOperationException($"The message '{type.Name}' is not registered for broadcast.");
        var content = type.Content.Write(message);
        return call.SaveAsync("message", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            foreach (var site in call.Sites)
                events.Add(work, new PageEvent(site, Topics.Broadcast(site), PageEventKind.Message, type.Name, call.Originator.ContactId, content));
        }
    }

    public Task SendToContactAsync<TMessage>(Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentOutOfRangeException.ThrowIfEqual(contactId, Guid.Empty);
        var type = Find(typeof(TMessage));
        if (type.IsBroadcast) throw new InvalidOperationException($"The message '{type.Name}' is a broadcast. Use {nameof(BroadcastAsync)}.");
        // Its receivers would not be checked with the rules that the registration promises.
        if (type.Scopes.Count > 0) throw new InvalidOperationException($"The message '{type.Name}' is registered for scopes. Use {nameof(SendAsync)}.");
        var content = type.Content.Write(message);
        return call.SaveAsync("message", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            foreach (var site in call.Sites) events.Add(work, new PageEvent(site, Topics.Contact(site, contactId), PageEventKind.Message, type.Name, contactId, content));
        }
    }

    private MessageDefinition Find(Type type) =>
        registrations.MessagesByType.GetValueOrDefault(type) ?? throw new InvalidOperationException($"{type.Name} is not registered as a message.");

    private Task SaveAsync(ScopeDefinition scope, ScopeKey key, PageEventKind kind, string subject, byte[]? content, CancellationToken cancellationToken)
    {
        var isShared = scope.SharedWith.Count > 0;
        var sites = scopes.Sites(scope);
        return call.SaveAsync(kind is PageEventKind.Message or PageEventKind.Others or PageEventKind.Self ? "message" : "live update", Add, cancellationToken);

        void Add(UnitOfWork work)
        {
            // Sites that share a scope have one topic, so one event reaches all of them.
            foreach (var site in isShared ? sites.Take(1) : sites)
                events.Add(work, new PageEvent(site, Topics.Scope(site, isShared, scope.Name, key), kind, subject, call.Originator.ContactId, content));
        }
    }
}
