namespace Portaqor;

/// <summary>One key with active, authorized subscriptions on this site. Multiple tabs of a contact count once.</summary>
public sealed record ActiveScope(string Key, int ContactCount);

/// <summary>
/// Approximate live presence on the call's site. Only scopes registered with <see cref="ScopeBuilder.TrackPresence(bool, bool)"/> participate.
/// A subscription signals interest. Never use these observations to decide access.
/// </summary>
public interface ILivePresence
{
    /// <summary>Distinct contacts following this key across all instances, including the caller if subscribed.</summary>
    Task<int> CountAsync(string scope, ScopeKey key, CancellationToken cancellationToken);

    /// <summary>
    /// Active keys in ordinal order. Each page inspects at most 100 keys and returns only those the caller may follow.
    /// A page can be empty and still have a continuation.
    /// </summary>
    Task<Page<ActiveScope>> ActiveAsync(string scope, PageRequest page, CancellationToken cancellationToken);

    /// <summary>Distinct contacts following this key, up to 100 per page. Requires explicit opt-in to contact IDs.</summary>
    Task<Page<Guid>> ViewersAsync(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken);
}
