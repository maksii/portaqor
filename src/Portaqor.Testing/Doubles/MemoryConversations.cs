using System.Collections.Frozen;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Echo;

namespace Portaqor.Testing;

internal enum ConversationPermission { End, Authors, Participants }

public sealed partial class EngineDouble
{
    private readonly Dictionary<ConversationAddress, Dictionary<(Guid Id, ConversationPermission Kind), FrozenDictionary<Guid, Guid>>> _people = [];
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
        SetPeople(scope, key, id, authors, site, ConversationPermission.Authors);
    }

    /// <summary>Sets the participating visits for an active conversation, including readers who have since left.</summary>
    public void SetConversationParticipants(string scope, ScopeKey key, Guid id, IReadOnlyDictionary<Guid, Guid> participants, string site = SiteName)
    {
        ArgumentNullException.ThrowIfNull(participants);
        SetPeople(scope, key, id, participants, site, ConversationPermission.Participants);
    }

    private void SetPeople(string scope, ScopeKey key, Guid id, IReadOnlyDictionary<Guid, Guid> people, string site, ConversationPermission kind)
    {
        var target = Sites.FirstOrDefault(candidate => candidate.Name == site) ?? throw new InvalidOperationException($"The site '{site}' is not registered.");
        var address = ConversationAt(target, scope, key, kind);
        var copy = people.ToFrozenDictionary();
        lock (_lock)
        {
            if (!_people.TryGetValue(address, out var rooms)) _people.Add(address, rooms = []);
            rooms[(id, kind)] = copy;
        }
    }

    internal ConversationAddress ConversationAt(SiteRuntime site, string name, ScopeKey key, ConversationPermission kind)
    {
        var scope = ScopeOf(name);
        CallScopes.CheckKey(scope, key);
        if (!scope.IsOn(site) || scope.Conversation is not { } definition)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        var address = new ConversationAddress(site.Environment.Name, site.Name, name, key.Value);
        var options = definition.Choose is { } choose ? choose(address) : definition.Options;
        if (options is null || options.Problem(definition.Keep, definition.Idle) is not null)
            throw new PortaqorException(ErrorCode.Denied, "No conversations here.");
        var allowed = kind switch
        {
            ConversationPermission.End => options.AllowServerEnd,
            ConversationPermission.Authors => options.ResolveAuthors,
            ConversationPermission.Participants => options.ResolveParticipants,
            _ => false,
        };
        if (!allowed) throw new PortaqorException(ErrorCode.Denied, "This conversation action is disabled.");
        return address;
    }

    internal IReadOnlyDictionary<Guid, Guid> PeopleOf(ConversationAddress address, Guid id, ConversationPermission kind)
    {
        lock (_lock) return _people.GetValueOrDefault(address)?.GetValueOrDefault((id, kind)) ?? FrozenDictionary<Guid, Guid>.Empty;
    }

    internal void EndConversation(ConversationAddress address, Guid? id)
    {
        lock (_lock)
        {
            _conversationEnds.Add((address, id));
            if (!_people.TryGetValue(address, out var rooms)) return;
            if (id is { } room)
            {
                rooms.Remove((room, ConversationPermission.Authors));
                rooms.Remove((room, ConversationPermission.Participants));
            }
            if (id is null || rooms.Count == 0) _people.Remove(address);
        }
    }
}

internal sealed class MemoryConversations(EngineDouble engine, CallState call) : IConversationControl
{
    public async Task EndAsync(string scope, ScopeKey key, Guid? id, CancellationToken cancellationToken)
    {
        var address = await CheckAsync(scope, key, ConversationPermission.End, cancellationToken);
        call.Effects.ThrowIfReadOnly("conversation end");
        engine.Stage.Add(() => engine.EndConversation(address, id));
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> AuthorsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken)
    {
        var address = await CheckAsync(scope, key, ConversationPermission.Authors, cancellationToken);
        return engine.PeopleOf(address, id, ConversationPermission.Authors);
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> ParticipantsAsync(string scope, ScopeKey key, Guid id, CancellationToken cancellationToken)
    {
        var address = await CheckAsync(scope, key, ConversationPermission.Participants, cancellationToken);
        return engine.PeopleOf(address, id, ConversationPermission.Participants);
    }

    private async Task<ConversationAddress> CheckAsync(string scope, ScopeKey key, ConversationPermission kind, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await call.Gate.PassAsync(token);
        return engine.ConversationAt(call.Site, scope, key, kind);
    }
}
