using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Rift;

/// <summary>
/// Signs in to a token address with a certificate, as OAuth's <c>private_key_jwt</c>. The files are read for every token, so replaced ones work without
/// a restart. Singleton.
/// </summary>
internal sealed class ClientCertificates(IHostEnvironment host, Notices notices, TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Warning = TimeSpan.FromDays(30);

    /// <summary>What Microsoft Entra ID asks for, which others accept as well.</summary>
    public string CreateAssertion(string service, ServiceSettings settings)
    {
        using var certificate = Load(service, settings.Certificate!);
        var now = time.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = settings.ClientId,
            Audience = settings.TokenUrl!.AbsoluteUri,
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = settings.ClientId!, [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("D") },
            IssuedAt = now,
            NotBefore = now,
            Expires = now + Lifetime,
            // The library adds the older x5t itself. Some servers still find the certificate by it.
            AdditionalHeaderClaims = new Dictionary<string, object> { ["x5t#S256"] = Base64UrlEncoder.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256)) },
            SigningCredentials = new SigningCredentials(new X509SecurityKey(certificate), SecurityAlgorithms.RsaSsaPssSha256)
            {
                // The certificate ends with this method.
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false },
            },
        });
    }

    /// <summary>
    /// Reads certificate and key, and tells staff when the certificate ends soon. Throws <see cref="ErrorCode.Failed"/> with the key path when the files
    /// cannot be used.
    /// </summary>
    public X509Certificate2 Load(string service, CertificateSettings settings)
    {
        X509Certificate2 certificate;
        try
        {
            var root = host.ContentRootPath;
            certificate = X509Certificate2.CreateFromPemFile(Path.Combine(root, settings.File), settings.KeyFile is { } key ? Path.Combine(root, key) : null);
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new PortaqorException(ErrorCode.Failed, $"{settings.Path} has no usable certificate with its private key in PEM form.", exception);
        }

        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa is null)
        {
            certificate.Dispose();
            throw new PortaqorException(ErrorCode.Failed, $"{settings.Path} needs a certificate with an RSA key.");
        }

        var end = certificate.NotAfter.ToUniversalTime();
        var left = end - time.GetUtcNow().UtcDateTime;
        notices.Set($"services/{service}", left > Warning ? [] : [$"The certificate of the service '{service}' {(left > TimeSpan.Zero ? "ends" : "ended")} on {end:yyyy-MM-dd}. Replace the files at {settings.Path}."], null);
        return certificate;
    }
}
