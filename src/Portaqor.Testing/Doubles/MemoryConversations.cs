using System.Collections.Frozen;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Echo;

namespace Portaqor.Testing;

public sealed partial class EngineDouble
{
    private readonly Dictionary<ConversationAddress, Dictionary<Guid, FrozenDictionary<Guid, Guid>>> _authors = [];
    private readonly List<(ConversationAddress Address, Guid? Id)> _conversationEnds = [];

    /// <summary>Committed calls to <c>Live.Conversations.EndAsync</c> in order. A null ID ends all conversations at that address.</summary>
    public IReadOnlyList<(ConversationAddress Address, Guid? Id)> ConversationEnds
    {
        get
        {
            lock (_lock) return [.. _conversationEnds];
        }
    }

    /// <summary>Sets the viewer references and contact IDs for an active conversation, including authors who have since left.</summary>
    /// <param name="scope">A registered scope that enables ResolveAuthors.</param>
    /// <param name="key">The key of the scope.</param>
    /// <param name="id">ID of the conversation.</param>
    /// <param name="authors">Viewer references mapped to contact IDs.</param>
    /// <param name="site">Site of the conversation. Defaults to customers.</param>
    public void SetConversationAuthors(string scope, ScopeKey key, Guid id, IReadOnlyDictionary<Guid, Guid> authors, string site = SiteName)
    {
        ArgumentNullException.ThrowIfNull(authors);
        var target = Sites.FirstOrDefault(candidate => candidate.Name == site) ?? throw new InvalidOperationException($"The site '{site}' is not registered.");
        var address = ConversationAt(target, scope, key, end: false);
        var copy = authors.ToFrozenDictionary();
        lock (_lock)
        {
            if (!_authors.TryGetValue(address, out var rooms)) _authors.Add(address, rooms = []);
            rooms[id] = copy;
        }
    }

    internal ConversationAddress ConversationAt(SiteRuntime site, string name, ScopeKey key, bool end)
    {
        var scope = ScopeOf(name);
        CallScopes.CheckKey(scope, key);
        if (!scope.IsOn(site) || scope.Conversation is not { } definition)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        var address = new ConversationAddress(site.Environment.Name, site.Name, name, key.Value);
        var options = definition.Choose is { } choose ? choose(address) : definition.Options;
        if (options is null || options.Problem(definition.Keep, definition.Idle) is not null)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        if (end ? !options.AllowServerEnd : !options.ResolveAuthors)
            throw new PortaqorException(ErrorCode.Denied, end ? "Server ends are disabled." : "Author resolution is disabled.");
        return address;
    }

    internal IReadOnlyDictionary<Guid, Guid> AuthorsOf(ConversationAddress address, Guid id)
    {
        lock (_lock) return _authors.GetValueOrDefault(address)?.GetValueOrDefault(id) ?? FrozenDictionary<Guid, Guid>.Empty;
    }

    internal void EndConversation(ConversationAddress address, Guid? id)
    {
        lock (_lock)
        {
            _conversationEnds.Add((address, id));
            if (!_authors.TryGetValue(address, out var rooms)) return;
            if (id is { } room) rooms.Remove(room);
            if (id is null || rooms.Count == 0) _authors.Remove(address);
        }
    }
}

internal sealed class MemoryConversations(EngineDouble engine, CallState call) : IConversationControl
{
    public async Task EndAsync(string scope, ScopeKey key, Guid? id, CancellationToken cancellationToken)
    {
        var address = await CheckAsync(scope, key, true, cancellationToken);
        call.Effects.ThrowIfReadOnly("conversation end");
        engine.Stage.Add(() => engine.EndConversation(address, id));
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> AuthorsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken)
    {
        var address = await CheckAsync(scope, key, false, cancellationToken);
        return engine.AuthorsOf(address, id);
    }

    private async Task<ConversationAddress> CheckAsync(string scope, ScopeKey key, bool end, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await call.Gate.PassAsync(token);
        return engine.ConversationAt(call.Site, scope, key, end);
    }
}
