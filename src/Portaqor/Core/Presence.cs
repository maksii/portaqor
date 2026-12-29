namespace Portaqor;

/// <summary>One key with active, authorized subscriptions on this site. Multiple tabs of a contact count once.</summary>
public sealed record ActiveScope(string Key, int ContactCount);

/// <summary>One contact with a key open, and what its page says about it.</summary>
/// <param name="ContactId">The contact. Choose what the reader may see of this viewer.</param>
/// <param name="Since">When the contact came. It stays the same over a reload and over several tabs, and begins again after the contact had left.</param>
/// <param name="Details">
/// What the page has set, checked like an input. Of several tabs the one that has set its details last counts, and after it the one before. Null without any.
/// </param>
public sealed record PresentContact<TDetails>(Guid ContactId, DateTimeOffset Since, TDetails? Details) where TDetails : class
{
    /// <summary>Opaque reference to this viewer for this site, scope, key and visit. Give the page this instead of the contact ID.</summary>
    public Guid Ref { get; init; }

    /// <summary>
    /// Verified web role names selected with <c>ViewerRoles</c> for this scope. Empty by default.
    /// For server-side display decisions only. Explicitly map any label the page may see.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Roles { get; init; } = [];
}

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

    /// <summary>Resolve 1 to 256 current viewer references for this key. A missing or expired reference fails the entire request.</summary>
    Task<LiveAudience> AudienceAsync(string scope, ScopeKey key, IReadOnlyCollection<Guid> references, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A test must override this member.");

    /// <summary>Distinct contacts following this key, up to 100 per page. Requires explicit opt-in to contact IDs.</summary>
    Task<Page<Guid>> ViewersAsync(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken);

    /// <summary>
    /// The same with the time since when each contact is there and what its page has set, for a scope with <see cref="ScopeBuilder.Details{TDetails}()"/>.
    /// The type is the one of the registration.
    /// </summary>
    Task<Page<PresentContact<TDetails>>> ViewersAsync<TDetails>(string scope, ScopeKey key, PageRequest page, CancellationToken cancellationToken) where TDetails : class =>
        throw new NotSupportedException("A test must override this member.");
}
