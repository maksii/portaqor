using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Portaqor.Rift;

/// <summary>
/// The keys that an OAuth issuer publishes at its OpenID Connect address. The library's own cache renews them in the background, so the first call
/// with a new key would be refused; here it waits for the answer.
/// </summary>
internal sealed class IssuerKeys(string caller, string issuer, HttpClient http, TimeProvider time) : IDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(12);

    /// <summary>An issuer that is away for longer could have withdrawn a key.</summary>
    private static readonly TimeSpan Usable = TimeSpan.FromHours(24);

    /// <summary>Between two questions, so that invented key IDs cannot flood the issuer.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _turn = new(1);
    private volatile Known? _known;
    private long? _askedAt;

    /// <summary>Throws <see cref="ErrorCode.Unavailable"/> when the issuer does not answer and no usable keys are known.</summary>
    /// <remarks><c>keyId</c>: From a token. An unknown one is a reason to ask again.</remarks>
    public async Task<IReadOnlyCollection<SecurityKey>> GetAsync(string? keyId, CancellationToken cancellationToken)
    {
        if (_known is { } known && Fits(known, keyId)) return known.Keys;
        await _turn.WaitAsync(cancellationToken);
        try
        {
            if (_known is { } now && Fits(now, keyId)) return now.Keys;
            if (_askedAt is { } last && time.GetElapsedTime(last) < Pause) return Old("was asked a moment ago", null);
            _askedAt = time.GetTimestamp();
            try
            {
                var address = $"{issuer.TrimEnd('/')}/.well-known/openid-configuration";
                var documents = new HttpDocumentRetriever(http) { RequireHttps = !new Uri(issuer).IsLoopback };
                // A caller that goes away must not end it, or strangers could keep the keys unknown. The client has a time limit.
                var found = await OpenIdConnectConfigurationRetriever.GetAsync(address, documents, CancellationToken.None);
                if (found.Issuer != issuer) return Old("calls itself differently, so Issuer is wrong", null);
                return (_known = new Known([.. found.SigningKeys], time.GetTimestamp())).Keys;
            }
            catch (Exception exception)
            {
                return Old("does not tell its keys", exception);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose() => _turn.Dispose();

    private bool Fits(Known known, string? keyId) =>
        time.GetElapsedTime(known.Since) < Fresh && (string.IsNullOrEmpty(keyId) || known.Keys.Any(key => key.KeyId == keyId));

    private IReadOnlyCollection<SecurityKey> Old(string reason, Exception? cause) => _known is { } known && time.GetElapsedTime(known.Since) < Usable ? known.Keys
        : throw new PortaqorException(ErrorCode.Unavailable, $"The issuer of the caller '{caller}' {reason}.", cause);

    private sealed record Known(IReadOnlyCollection<SecurityKey> Keys, long Since);
}
