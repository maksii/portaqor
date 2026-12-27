using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;

namespace Portaqor.Sigil;

/// <summary>
/// Microsoft's handler with explicit settings, and the checks that it does not make. There is no cache of results: a check costs about 50
/// microseconds, and a cached answer would outlive the token or the key.
/// </summary>
internal sealed class PortalTokenVerifier(PortalKeys keys, TimeProvider time) : IPortalTokenVerifier
{
    /// <summary>A token with every personal field filled has less than 5,000 characters.</summary>
    private const int MaxLength = 8192;

    private static readonly TimeSpan ClockDifference = TimeSpan.FromSeconds(60);
    private static readonly SearchValues<char> Characters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.");
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = MaxLength };

    private readonly ConcurrentDictionary<SiteRuntime, TokenValidationParameters> _parameters = new();

    public async ValueTask<TokenResult> VerifyAsync(SiteRuntime site, string token, CancellationToken cancellationToken)
    {
        try
        {
            return await CheckAsync(site, token);
        }
        catch (Exception)
        {
            // The parser throws several types for a text that is no token. The exception can contain a part of it, so it ends here.
            return new TokenResult.Refused(TokenFailure.Malformed);
        }
    }

    private async Task<TokenResult> CheckAsync(SiteRuntime site, string token)
    {
        // The handler also accepts padding, so one signature would have several spellings.
        if (token.Length is 0 or > MaxLength || token.AsSpan().ContainsAnyExcept(Characters)) return Refused(TokenFailure.Malformed);
        var pinned = keys.Of(site);
        if (pinned.Count == 0) return Refused(TokenFailure.Signature);
        var jwt = Handler.ReadJsonWebToken(token);
        if (jwt.Alg != SecurityAlgorithms.RsaSha256) return Refused(TokenFailure.Algorithm);
        // "crit" names rules that a reader must know, and Portaqor knows none.
        if (jwt.Typ != "JWT" || jwt.TryGetHeaderValue<object>("crit", out _)) return Refused(TokenFailure.Header);

        var result = await Handler.ValidateTokenAsync(jwt, _parameters.GetOrAdd(site, Parameters, pinned));
        if (!result.IsValid) return Refused(Reason(result.Exception));

        var now = time.GetUtcNow();
        if (pinned.First(key => key.Fingerprint == jwt.SigningKey.KeyId).EndsAt <= now) return Refused(TokenFailure.KeyEnded);
        if (!HasUniqueNames(token.AsSpan(0, token.IndexOf('.'))) || !HasUniqueNames(jwt.EncodedPayload)) return Refused(TokenFailure.Malformed);
        if (!jwt.Audiences.SequenceEqual([site.Settings.ClientId]) || !jwt.TryGetPayloadValue<string>("appid", out var application) || application != site.Settings.ClientId) return Refused(TokenFailure.Client);
        if (!Guid.TryParseExact(jwt.Subject, "D", out var contact) || contact == Guid.Empty) return Refused(TokenFailure.Subject);
        return new TokenResult.Accepted(contact, new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero));
    }

    private TokenValidationParameters Parameters(SiteRuntime site, IReadOnlyList<PinnedKey> pinned) => new()
    {
        ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        ValidTypes = ["JWT"],
        IssuerSigningKeys = pinned.Select(key => key.Key).ToArray(),
        // A portal names no key in its tokens. A token that names one anyway does not make Portaqor look for it.
        TryAllIssuerSigningKeys = true,
        ValidateIssuerSigningKey = true,
        RequireSignedTokens = true,
        ValidIssuers = site.Settings.Issuers,
        ValidAudience = site.Settings.ClientId,
        RequireAudience = true,
        RequireExpirationTime = true,
        LifetimeValidator = IsInTime,
    };

    /// <summary>The rule of the handler, with the clock of the service. The handler lets nobody set its own.</summary>
    private bool IsInTime(DateTime? notBefore, DateTime? expires, SecurityToken token, TokenValidationParameters parameters)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (expires is null) throw new SecurityTokenNoExpirationException();
        if (notBefore >= expires) return false;
        if (expires < now - ClockDifference) throw new SecurityTokenExpiredException();
        if (notBefore > now + ClockDifference) throw new SecurityTokenNotYetValidException();
        return true;
    }

    private static TokenResult.Refused Refused(TokenFailure reason) => new(reason);

    private static TokenFailure Reason(Exception exception) => exception switch
    {
        SecurityTokenExpiredException or SecurityTokenNoExpirationException => TokenFailure.Expired,
        SecurityTokenNotYetValidException => TokenFailure.NotYetValid,
        SecurityTokenInvalidIssuerException => TokenFailure.Issuer,
        SecurityTokenInvalidAudienceException => TokenFailure.Client,
        SecurityTokenInvalidAlgorithmException => TokenFailure.Algorithm,
        SecurityTokenInvalidTypeException => TokenFailure.Header,
        SecurityTokenInvalidSignatureException or SecurityTokenInvalidSigningKeyException => TokenFailure.Signature,
        _ => TokenFailure.Malformed,
    };

    /// <summary>Of two equal names the handler takes the last one, and another reader may take the first.</summary>
    private static bool HasUniqueNames(ReadOnlySpan<char> encoded)
    {
        var reader = new Utf8JsonReader(Base64Url.DecodeFromChars(encoded));
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.PropertyName && reader.CurrentDepth == 1 && !names.Add(reader.GetString()!)) return false;
        }

        return true;
    }
}
