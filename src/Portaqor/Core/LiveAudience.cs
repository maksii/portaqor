namespace Portaqor;

/// <summary>Signed-in contacts who hold any named web role or have any listed ID, evaluated on each receiving site.</summary>
public sealed class LiveAudience
{
    /// <summary>Specify one or both lists. A stream matching more than once still receives just one message.</summary>
    /// <param name="roles">Up to 64 exact, case-sensitive web role names.</param>
    /// <param name="contacts">Up to 256 contact IDs.</param>
    public LiveAudience(IReadOnlyCollection<string>? roles = null, IReadOnlyCollection<Guid>? contacts = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(roles?.Count ?? 0, 64, nameof(roles));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(contacts?.Count ?? 0, 256, nameof(contacts));
        Roles = Array.AsReadOnly<string>(roles is null ? [] : [.. roles.Distinct(StringComparer.Ordinal)]);
        Contacts = Array.AsReadOnly<Guid>(contacts is null ? [] : [.. contacts.Distinct()]);
        if (Roles.Count == 0 && Contacts.Count == 0) throw new ArgumentException("Supply at least one web role or contact.");
        if (Roles.Any(role => string.IsNullOrWhiteSpace(role) || role.Contains('\0'))) throw new ArgumentException("Supply valid web role names.", nameof(roles));
        if (Contacts.Contains(Guid.Empty)) throw new ArgumentException("Supply non-empty contact IDs.", nameof(contacts));
    }

    /// <summary>The web roles, each once.</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>The contact IDs, each once.</summary>
    public IReadOnlyList<Guid> Contacts { get; }
}
