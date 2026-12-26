using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Portaqor.Sigil;

/// <summary>Reads the one RSA public key in a PEM text: a certificate, or the bare key that a portal publishes.</summary>
internal static class PublicKeyFile
{
    /// <summary>What a portal's key file can be at most. Everything larger is something else.</summary>
    public const int MaxLength = 65_536;

    private const int MinBits = 2048;

    /// <summary>
    /// Throws <see cref="FormatException"/> with the end of a sentence about the file. It never contains anything of the file, because the
    /// wrong file can be a private key.
    /// </summary>
    public static (RSAParameters Key, DateTimeOffset? EndsAt) Read(ReadOnlySpan<char> pem)
    {
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
            throw new FormatException("has a private key. Whoever has it can sign in as any user, so remove it from here and replace the portal's certificate");
        if (!PemEncoding.TryFind(pem, out var found)) throw new FormatException("is not a PEM file");
        if (PemEncoding.TryFind(pem[found.Location.End..], out _)) throw new FormatException("has more than one key or certificate. Keep only the one of the portal");
        return ReadBlock(pem, found);
    }

    /// <summary>Names a key in messages, and tells whether two keys are the same.</summary>
    public static string Fingerprint(RSAParameters key)
    {
        using var rsa = RSA.Create(key);
        return Convert.ToHexStringLower(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
    }

    private static (RSAParameters Key, DateTimeOffset? EndsAt) ReadBlock(ReadOnlySpan<char> pem, PemFields block)
    {
        try
        {
            switch (pem[block.Label])
            {
                case "CERTIFICATE":
                    using (var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(pem[block.Base64Data].ToString())))
                    using (var rsa = certificate.GetRSAPublicKey())
                        return (Checked(rsa), new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
                case "PUBLIC KEY" or "RSA PUBLIC KEY":
                    using (var rsa = RSA.Create())
                    {
                        rsa.ImportFromPem(pem);
                        return (Checked(rsa), null);
                    }

                default:
                    throw new FormatException("is neither a certificate nor a public key");
            }
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            throw new FormatException("has no RSA key that can be read. Portals sign with RSA", exception);
        }
    }

    private static RSAParameters Checked(RSA? rsa)
    {
        if (rsa is null) throw new FormatException("has another kind of key. Portals sign with RSA");
        if (rsa.KeySize < MinBits) throw new FormatException($"has an RSA key with less than {MinBits} bits");
        return rsa.ExportParameters(includePrivateParameters: false);
    }
}
