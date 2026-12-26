using Portaqor.Configuration;

namespace Portaqor.Threshold;

/// <summary>One contact on one site. The same person can have other roles on another site.</summary>
internal readonly record struct ContactKey(SiteRuntime Site, Guid ContactId);

/// <summary>What Dataverse knows about a contact on a site. Immutable.</summary>
internal sealed record ContactFacts
{
    /// <summary>A contact that is inactive or does not exist has nothing.</summary>
    public static ContactFacts Inactive { get; } = new();

    public bool IsActive { get; init; }

    /// <summary>The parent customer, when it is an account.</summary>
    public Guid? ParentAccount { get; init; }

    /// <summary>Roles with a direct link, also inactive ones and those of no site. <see cref="SiteModel.RolesOf"/> says which count.</summary>
    public IReadOnlyCollection<Guid> AssignedRoles { get; init; } = [];

    /// <summary>Active rows of <c>powerpagesusermapping</c>, of every site. Only read for a site with enhanced authorization.</summary>
    public IReadOnlyList<UserMapping> Mappings { get; init; } = [];
}

/// <summary>A link from a contact to a Dataverse user.</summary>
/// <param name="Website">Null when the row does not say it.</param>
/// <param name="User">Null when the row or the user is incomplete.</param>
/// <param name="IsUsable">The user is enabled and managed by the system.</param>
internal sealed record UserMapping(Guid? Website, Guid? User, bool IsUsable)
{
    /// <summary>The user is mapped to another contact as well. Its roles and filters are then not those of this contact.</summary>
    public bool IsShared { get; init; }

    /// <summary>Security roles of the user, given directly.</summary>
    public IReadOnlyCollection<Guid> SecurityRoles { get; init; } = [];
}

/// <summary>Finds the user that Power Pages made for a contact.</summary>
internal static class MappedUserDirectory
{
    /// <summary>Exactly one usable user for exactly this site, or the reason why there is none.</summary>
    public static (UserMapping? Mapping, MappedUser? User, string? Reason) Find(SiteModel site, Guid contactId, ContactFacts facts)
    {
        if (!facts.IsActive) return (null, null, "The contact is not active.");
        var own = facts.Mappings.Where(mapping => mapping.Website == site.Site.WebsiteId).ToList();
        if (own.Count == 0 && site.IsOnlyEnhancedSite && facts.Mappings is [{ Website: null }]) own = [.. facts.Mappings];
        return own switch
        {
            [] => (null, null, "The contact has no mapped user on this site. Power Pages makes one at the first sign-in."),
            [{ User: { } user, IsUsable: true, IsShared: false } mapping] when user != Guid.Empty => (mapping, MappedUser.Of(user), null),
            [{ IsShared: true }] => (null, null, "The mapped user of the contact is mapped to another contact as well."),
            [_] => (null, null, "The mapped user of the contact is missing, disabled or not managed by the system."),
            _ => (null, null, "The contact has several mapped users on this site."),
        };
    }
}
