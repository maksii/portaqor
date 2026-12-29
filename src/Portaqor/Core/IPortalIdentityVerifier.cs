using Microsoft.AspNetCore.Http;

namespace Portaqor;

/// <summary>Checks a page request for an application endpoint that makes its own authorization decision.</summary>
/// <remarks>
/// Registered by <c>AddPortaqor</c>. Verification uses the pinned keys and does not query Dataverse or PostgreSQL.
/// The application must check access, including whether the contact is active, before it serves the request.
/// </remarks>
public interface IPortalIdentityVerifier
{
    /// <summary>Checks the origin, page headers and bearer token for one configured site.</summary>
    /// <param name="site">The exact site name selected by the application, independently of the token.</param>
    /// <param name="request">The incoming request. The body is left untouched.</param>
    /// <returns>The verified identity, or null if the request is refused.</returns>
    ValueTask<PortalIdentity?> VerifyAsync(string site, HttpRequest request);
}

/// <summary>The identity in a verified portal token. It grants no rights.</summary>
public sealed class PortalIdentity
{
    /// <summary>Makes an identity, for a test with an <see cref="IPortalIdentityVerifier"/> of its own. Only the verifier of the host says who has called.</summary>
    public PortalIdentity(SiteInfo site, Guid contactId, DateTimeOffset expiresAt) => (Site, ContactId, ExpiresAt) = (site, contactId, expiresAt);

    /// <summary>The site whose settings and pinned keys verified the token.</summary>
    public SiteInfo Site { get; }

    /// <summary>The contact named by the token.</summary>
    public Guid ContactId { get; }

    /// <summary>The expiry in the token, without clock tolerance.</summary>
    public DateTimeOffset ExpiresAt { get; }
}
