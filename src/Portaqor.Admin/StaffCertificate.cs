using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Admin;

/// <summary>The certificate that proves the staff page to the identity provider, in place of a client secret.</summary>
internal static class StaffCertificate
{
    public static X509Certificate2 Load(CertificateSettings settings, IHostEnvironment host)
    {
        var file = Path.Combine(host.ContentRootPath, settings.File);
        return X509Certificate2.CreateFromPemFile(file, settings.KeyFile is { } key ? Path.Combine(host.ContentRootPath, key) : file);
    }

    /// <summary>
    /// What is wrong with the files. An error stops the start, because it is a mistake in the configuration. An end date is none: it comes by itself.
    /// </summary>
    public static (string? Error, string? Warning, bool CanSignIn) Inspect(CertificateSettings settings, IHostEnvironment host, DateTimeOffset now)
    {
        try
        {
            using var loaded = Load(settings, host);
            if (loaded.GetRSAPrivateKey() is null) return ($"{settings.Path} must have an RSA key.", null, false);
            var end = new DateTimeOffset(loaded.NotAfter.ToUniversalTime());
            if (end <= now) return (null, $"{settings.Path} ended on {end:yyyy-MM-dd}. Nobody can sign in to the staff page. Replace the certificate.", false);
            return (null, end <= now.AddDays(30) ? $"{settings.Path} ends on {end:yyyy-MM-dd}. Nobody can sign in to the staff page afterwards." : null, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return ($"{settings.Path} cannot be read: {exception.GetType().Name}.", null, false);
        }
    }

    /// <summary>A signed statement for one request to the token address, valid for five minutes.</summary>
    public static string Sign(X509Certificate2 certificate, string clientId, string tokenAddress, DateTimeOffset now) => new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(
        new SecurityTokenDescriptor
        {
            Issuer = clientId,
            Audience = tokenAddress,
            Claims = new Dictionary<string, object> { ["sub"] = clientId, ["jti"] = Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture) },
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.UtcDateTime.AddMinutes(5),
            SigningCredentials = new X509SigningCredentials(certificate, SecurityAlgorithms.RsaSsaPssSha256),
            AdditionalHeaderClaims = new Dictionary<string, object> { ["x5t#S256"] = Base64UrlEncoder.Encode(certificate.GetCertHash(HashAlgorithmName.SHA256)) },
        });
}

/// <summary>A certificate that cannot be read would be noticed only when somebody signs in.</summary>
internal sealed class StaffCertificateCheck(PortaqorSettings settings, IHostEnvironment host, TimeProvider time) : IStartupCheck
{
    public int Order => 60;

    public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        if (settings.Admin!.Certificate is not { } certificate) return Task.CompletedTask;
        var (error, warning, _) = StaffCertificate.Inspect(certificate, host, time.GetUtcNow());
        if (error is not null) report.Error(error);
        if (warning is not null) report.Warning(warning);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Warns before the certificate ends and after it, also in a service that runs for months. An ended one stops only the sign-in of staff: the pages of
/// the portals do not need it, so it must not keep an instance from starting.
/// </summary>
internal sealed class StaffCertificateWatch(PortaqorSettings settings, IHostEnvironment host, TimeProvider time, Notices notices) : IExpiryWatch, IDependencyHealth
{
    /// <summary>What the startup check said under this name is replaced, so it does not show twice and goes when the files are replaced.</summary>
    private const string Source = "startup/" + nameof(StaffCertificateCheck);

    public string Name => "staff-sign-in";

    public bool IsUsed => settings.Admin?.Certificate is not null;

    public IReadOnlyDictionary<string, long> Usage { get; } = new Dictionary<string, long>();

    public ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(settings.Admin?.Certificate is not { } certificate || StaffCertificate.Inspect(certificate, host, time.GetUtcNow()).CanSignIn);

    public void Look()
    {
        if (settings.Admin?.Certificate is not { } certificate) return;
        var (error, warning, _) = StaffCertificate.Inspect(certificate, host, time.GetUtcNow());
        notices.Set(Source, [.. new[] { error, warning }.OfType<string>()], null);
    }
}
