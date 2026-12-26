using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Portaqor.Release;

/// <summary>
/// Signs the packages of <c>artifacts/packages</c> and verifies the signatures. Without a certificate it is a rehearsal with a key that
/// exists only while it runs. The release workflow signs with its own identity instead; a maintainer with a certificate passes it here.
/// </summary>
public static class Signing
{
    /// <summary>Signs a copy of every package into <c>artifacts/signed</c>.</summary>
    public static Report Run(string root, string? certificate, string? password, string? timestamper)
    {
        var report = new Report();
        var source = Path.Combine(root, "artifacts", "packages");
        if (!Directory.Exists(source) || Directory.GetFiles(source, "*nupkg").Length == 0)
        {
            report.Problems.Add("There are no packages in artifacts/packages. Build them first with the command 'packages'.");
            return report;
        }
        var target = Path.Combine(root, "artifacts", "signed");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));

        var work = Directory.CreateTempSubdirectory("pq-sign-").FullName;
        try
        {
            var rehearsal = certificate is null;
            if (rehearsal) (certificate, password) = ThrowawayCertificate(work);
            using var loaded = X509CertificateLoader.LoadPkcs12FromFile(certificate!, password);
            var trust = TrustFile(work, "trust.config", loaded.GetCertHashString(HashAlgorithmName.SHA256), rehearsal);
            var other = TrustFile(work, "other.config", new string('0', 64), rehearsal);
            foreach (var package in Directory.GetFiles(target, "*nupkg"))
            {
                string[] stamp = timestamper is null ? [] : ["--timestamper", timestamper];
                Repo.Run("dotnet", ["nuget", "sign", package, "--certificate-path", certificate!, "--certificate-password", password!, "--overwrite", .. stamp], work).Success();
                Verify(package, trust, work, expected: true, "is signed and verifies", report);
                Verify(package, other, work, expected: false, "is refused for another signer", report);
                var changed = Path.Combine(work, "changed-" + Path.GetFileName(package));
                Tamper(package, changed);
                Verify(changed, trust, work, expected: false, "is refused when its content was changed", report);
            }
            foreach (var tarball in Directory.GetFiles(target, "*.tgz")) SignFile(tarball, loaded, work, report);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
        if (certificate is not null && !certificate.StartsWith(work, StringComparison.Ordinal))
        {
            report.Checked.Add("Signed with the given certificate.");
            // Without a time stamp a signature stops to be valid when the certificate expires.
            if (timestamper is null) report.NotChecked.Add("The signatures have no time stamp: pass --timestamper with the address of the authority.");
        }
        else report.Checked.Add("Signed with a throwaway key: a rehearsal, not a release.");
        return report;
    }

    private static (string Path, string Password) ThrowawayCertificate(string work)
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=Portaqor signing rehearsal", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], critical: true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var path = Path.Combine(work, "rehearsal.pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        return (path, password);
    }

    private static string TrustFile(string work, string name, string fingerprint, bool selfSigned)
    {
        var path = Path.Combine(work, name);
        File.WriteAllText(path, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config><add key="signatureValidationMode" value="require" /></config>
              <trustedSigners>
                <author name="signer">
                  <certificate fingerprint="{fingerprint}" hashAlgorithm="SHA256" allowUntrustedRoot="{(selfSigned ? "true" : "false")}" />
                </author>
              </trustedSigners>
            </configuration>
            """);
        return path;
    }

    private static void Verify(string package, string config, string work, bool expected, string meaning, Report report)
    {
        var result = Repo.Run("dotnet", ["nuget", "verify", "--all", package, "--configfile", config, "-v", "normal"], work);
        var name = Path.GetFileName(package);
        if ((result.Code == 0) == expected) report.Checked.Add($"{name} {meaning}");
        else report.Problems.Add($"{name}: the check that it {meaning} failed. {result.Output}{result.Error}");
    }

    private static void Tamper(string package, string target)
    {
        File.Copy(package, target);
        using var archive = System.IO.Compression.ZipFile.Open(target, System.IO.Compression.ZipArchiveMode.Update);
        using var stream = archive.CreateEntry("added-after-signing.txt").Open();
        stream.Write("changed"u8);
    }

    /// <summary>A detached signature of a file that is not a NuGet package, with the same key, that OpenSSL can verify.</summary>
    private static void SignFile(string file, X509Certificate2 certificate, string work, Report report)
    {
        var name = Path.GetFileName(file);
        using var key = certificate.GetRSAPrivateKey();
        if (key is null || !Repo.Has("openssl"))
        {
            report.NotChecked.Add($"{name} was not signed: that needs a certificate with an RSA key, and openssl on the PATH.");
            return;
        }
        var publicKey = file + ".pub.pem";
        var signature = file + ".sig";
        File.WriteAllText(publicKey, key.ExportSubjectPublicKeyInfoPem());
        File.WriteAllBytes(signature, key.SignData(File.ReadAllBytes(file), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var changed = Path.Combine(work, name);
        File.Copy(file, changed);
        using (var stream = new FileStream(changed, FileMode.Append)) stream.WriteByte(0);
        var good = Repo.Run("openssl", ["dgst", "-sha256", "-verify", publicKey, "-signature", signature, file], work);
        var bad = Repo.Run("openssl", ["dgst", "-sha256", "-verify", publicKey, "-signature", signature, changed], work);
        if (good.Code == 0 && bad.Code != 0) report.Checked.Add($"{name} is signed, verifies with OpenSSL, and is refused when changed");
        else report.Problems.Add($"{name}: signing or verifying failed.");
    }
}
