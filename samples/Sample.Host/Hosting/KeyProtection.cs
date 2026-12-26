using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace Sample.Hosting;

/// <summary>
/// Portaqor keeps the Data Protection keys in PostgreSQL. They protect the cookies of the staff page and the tokens of list pages. Whoever reads the
/// database can read them, unless the host encrypts them with a key that is not in the database. This does it with a certificate from mounted files.
/// </summary>
public static class KeyProtection
{
    /// <summary>
    /// Settings: <c>CertificateFile</c> and <c>KeyFile</c> (PEM; the key may be in the certificate file). To replace the certificate, name the old one in
    /// <c>PreviousCertificateFile</c> and <c>PreviousKeyFile</c> until the keys that it protects have expired (90 days). Without settings nothing changes.
    /// </summary>
    public static IServiceCollection ProtectKeys(this IServiceCollection services, IConfigurationSection settings)
    {
        if (settings["CertificateFile"] is not { Length: > 0 } file) return services;
        var current = Load(file, settings["KeyFile"]);
        X509Certificate2[] readable = settings["PreviousCertificateFile"] is { Length: > 0 } previous
            ? [current, Load(previous, settings["PreviousKeyFile"])]
            : [current];

        // Encrypting needs the certificate only, decrypting its private key. Both must be said, or keys cannot be read again.
        services.AddDataProtection().ProtectKeysWithCertificate(current).UnprotectKeysWithAnyCertificate(readable);
        return services;
    }

    private static X509Certificate2 Load(string certificate, string? key) => X509Certificate2.CreateFromPemFile(certificate, string.IsNullOrEmpty(key) ? null : key);
}
