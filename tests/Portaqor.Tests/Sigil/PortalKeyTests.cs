using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Hosting;
using Portaqor.Sigil;
using Portaqor.TestKit;

namespace Portaqor.Tests.Sigil;

public sealed class PortalKeyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_certificate_and_both_forms_of_a_public_key_are_read()
    {
        using var key = new PortalKey();
        using var pinned = new PinnedKeys();
        pinned.Pin("customers", 0, key.CertificatePem(TimeSpan.FromDays(100))).Pin("customers", 1, key.PublicPem, "2090-12-31").Pin("customers", 2, key.Rsa.ExportRSAPublicKeyPem());

        Assert.Empty(await pinned.LoadAsync());

        var keys = pinned.Keys.Of(pinned.Customers);
        Assert.Equal(3, keys.Count);
        Assert.Single(keys.Select(found => found.Fingerprint).Distinct());
        Assert.InRange(keys[0].EndsAt!.Value, DateTimeOffset.UtcNow.AddDays(99), DateTimeOffset.UtcNow.AddDays(101));
        Assert.Equal(new DateTimeOffset(2091, 1, 1, 0, 0, 0, TimeSpan.Zero), keys[1].EndsAt);
        Assert.Null(keys[2].EndsAt);
    }

    public static TheoryData<string, string> WrongFiles()
    {
        using var rsa = RSA.Create(2048);
        using var small = RSA.Create(1024);
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var portal = new PortalKey();
        using var curveCertificate = new CertificateRequest("CN=portal.test", curve, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = new CertificateRequest("CN=portal.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        return new()
        {
            { "has a private key", rsa.ExportRSAPrivateKeyPem() },
            { "has a private key", rsa.ExportPkcs8PrivateKeyPem() },
            { "has a private key", rsa.ExportEncryptedPkcs8PrivateKeyPem("password", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)) },
            { "has a private key", $"{portal.CertificatePem()}\n{rsa.ExportPkcs8PrivateKeyPem()}" },
            { "has a private key", $"{rsa.ExportSubjectPublicKeyInfoPem()}\n{rsa.ExportRSAPrivateKeyPem()}" },
            { "is not a PEM file", Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12, "password")) },
            { "has another kind of key", curveCertificate.ExportCertificatePem() },
            { "has no RSA key", curve.ExportSubjectPublicKeyInfoPem() },
            { "less than 2048 bits", small.ExportSubjectPublicKeyInfoPem() },
            { "more than one", $"{portal.PublicPem}\n{portal.PublicPem}" },
            { "neither a certificate", PemEncoding.WriteString("CERTIFICATE REQUEST", [1, 2, 3]) },
            { "has no RSA key", PemEncoding.WriteString("CERTIFICATE", [1, 2, 3]) },
            { "is not a PEM file", "" },
            { "too large", new string('x', 70_000) },
        };
    }

    [Theory]
    [MemberData(nameof(WrongFiles), DisableDiscoveryEnumeration = true)]
    public async Task A_file_that_is_no_public_rsa_key_stops_the_start(string reason, string content)
    {
        using var pinned = new PinnedKeys();
        pinned.Pin("customers", 0, content);

        var error = Assert.Single(await pinned.LoadAsync());

        Assert.StartsWith("Portaqor:Sites:customers:PublicKeys:0: 'customers-0.pem' ", error, StringComparison.Ordinal);
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.DoesNotContain("MII", error, StringComparison.Ordinal);
        Assert.Empty(pinned.Keys.Of(pinned.Partners));
    }

    [Fact]
    public async Task Every_missing_file_is_named()
    {
        using var pinned = new PinnedKeys();
        pinned.Set("Portaqor:Sites:customers:PublicKeys:0:File", "gone.pem").Set("Portaqor:Sites:shop:PublicKeys:0:File", "nowhere/gone.pem");

        Assert.Equal(2, (await pinned.LoadAsync()).Count);
    }

    [Fact]
    public async Task The_end_of_a_certificate_is_announced_30_and_14_days_before()
    {
        using var key = new PortalKey();
        using var pinned = new PinnedKeys();
        pinned.Pin("customers", 0, key.CertificatePem(TimeSpan.FromDays(60)));
        Assert.Empty(await pinned.LoadAsync());
        Assert.Empty(pinned.Notices.Current);

        Assert.Equal("", After(29));
        Assert.Contains("in less than 30 days", After(2), StringComparison.Ordinal);
        Assert.Contains("in less than 14 days", After(16), StringComparison.Ordinal);
        Assert.Contains("is not accepted any more", After(15), StringComparison.Ordinal);

        string After(int days)
        {
            pinned.Time.Advance(TimeSpan.FromDays(days));
            return string.Concat(pinned.Keys.Warnings(pinned.Customers));
        }
    }

    [Fact]
    public async Task A_bare_key_without_an_end_is_named_at_the_start()
    {
        using var key = new PortalKey();
        using var pinned = new PinnedKeys();
        pinned.Pin("customers", 0, key.PublicPem);
        await pinned.LoadAsync();

        var (source, text) = Assert.Single(pinned.Notices.Current);

        Assert.Equal("keys/customers", source);
        Assert.Contains("Add ExpiresOn", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_key_of_the_portal_is_noticed_and_a_silent_portal_is_no_error()
    {
        await using var portal = await new FakePortal().StartAsync();
        using var pinned = new PinnedKeys(portal);
        pinned.Set("Portaqor:Sites:customers:Origin", portal.Url.ToString().TrimEnd('/'));
        // These do not exist, like a private portal that refuses Portaqor.
        pinned.Set("Portaqor:Sites:partners:Origin", $"http://127.0.0.1:{FreePort.Next()}").Set("Portaqor:Sites:shop:Origin", $"http://127.0.0.1:{FreePort.Next()}");
        await pinned.LoadAsync();
        var state = new StartupState();
        var other = new Looked();
        using var watch = new PortalKeyWatch(pinned.Settings, pinned.Sites, pinned.Keys, pinned.Notices, state, pinned.Time, [other], NullLogger<PortalKeyWatch>.Instance);
        await watch.StartAsync(Token);
        Assert.Empty(portal.Requests);

        state.Complete([]);
        await Eventually.TrueAsync(() => pinned.Notices.Current.Count == 2);
        Assert.All(pinned.Notices.Current, notice => Assert.Contains("could not be read", notice.Text, StringComparison.Ordinal));
        Assert.DoesNotContain(pinned.Notices.Current, notice => notice.Source == "keys/customers");

        // What ends on a date in other modules is looked at as often.
        Assert.Equal(1, other.Times);
        portal.Rotate();
        pinned.Time.Advance(TimeSpan.FromHours(1));
        await Eventually.TrueAsync(() => other.Times == 2);
        await Eventually.TrueAsync(() => pinned.Notices.Current.Any(notice => notice.Source == "keys/customers"));
        var text = pinned.Notices.Current.Single(notice => notice.Source == "keys/customers").Text;
        Assert.Contains("a key that is not pinned", text, StringComparison.Ordinal);
        Assert.Contains(PublicKeyFile.Fingerprint(portal.Key.Rsa.ExportParameters(false)), text, StringComparison.Ordinal);

        // Only the portal's own address was asked, and nothing was taken over.
        Assert.All(portal.Requests, request => Assert.Equal("GET /_services/auth/publickey", $"{request.Method} {request.Address}"));
        Assert.Single(pinned.Keys.Of(pinned.Customers));
        await watch.StopAsync(Token);
    }

    [Fact]
    public async Task A_round_that_fails_does_not_end_the_watch()
    {
        using var pinned = new PinnedKeys();
        await pinned.LoadAsync();
        var state = new StartupState();
        state.Complete([]);
        var other = new Looked { Failure = new UnauthorizedAccessException("The certificate cannot be read.") };
        using var watch = new PortalKeyWatch(pinned.Settings, pinned.Sites, pinned.Keys, pinned.Notices, state, pinned.Time, [other], NullLogger<PortalKeyWatch>.Instance);
        await watch.StartAsync(Token);

        await Eventually.PassesAsync(() =>
        {
            pinned.Time.Advance(TimeSpan.FromHours(1));
            Assert.True(other.Times >= 3, $"{other.Times} rounds.");
            return Task.CompletedTask;
        });
        await watch.StopAsync(Token);
    }

    private sealed class Looked : IExpiryWatch
    {
        public int Times { get; private set; }

        public Exception? Failure { get; init; }

        public void Look()
        {
            Times++;
            if (Failure is not null) throw Failure;
        }
    }
}
