using Portaqor.Configuration;

namespace Portaqor.Sigil;

/// <summary>
/// Verifies the token of a portal. Singleton, safe for concurrent use. It proves who somebody is and nothing else: whether the
/// contact is active and what it may do is a question for Threshold.
/// </summary>
internal interface IPortalTokenVerifier
{
    /// <summary>
    /// Checks signature, algorithm, issuer, client and time against the settings of exactly this site. It uses only pinned keys and
    /// never opens a connection.
    /// </summary>
    /// <remarks><c>token</c>: Without "Bearer ". It is never logged, stored or put into an exception.</remarks>
    /// <returns>Never throws for a bad token. The reason of a refusal is for the log only; the page always gets 401.</returns>
    ValueTask<TokenResult> VerifyAsync(SiteRuntime site, string token, CancellationToken cancellationToken);
}

/// <summary>The result of a verification.</summary>
internal abstract record TokenResult
{
    private TokenResult() { }

    /// <remarks><c>ExpiresAt</c>: When streams with this token must end.</remarks>
    internal sealed record Accepted(Guid ContactId, DateTimeOffset ExpiresAt) : TokenResult;

    internal sealed record Refused(TokenFailure Reason) : TokenResult;
}

/// <summary>Why a token was refused.</summary>
internal enum TokenFailure
{
    /// <summary>Not a signed JSON web token, too long, with a content that cannot be read, or with a claim that appears twice.</summary>
    Malformed,

    /// <summary>Another type of token, or one with extensions that must be understood.</summary>
    Header,

    /// <summary>Another algorithm than RS256, or none.</summary>
    Algorithm,

    /// <summary>No pinned key made this signature.</summary>
    Signature,

    /// <summary>The key is pinned, but its certificate has ended.</summary>
    KeyEnded,
    Issuer,

    /// <summary>The client ID in the token is empty or not the one of the site.</summary>
    Client,

    /// <summary>The end has passed, or the token has none.</summary>
    Expired,
    NotYetValid,

    /// <summary>The subject is not the ID of a contact, as for a visitor who is not signed in.</summary>
    Subject,
}
