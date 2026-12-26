using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Portaqor.TestKit;

/// <summary>
/// A token of the Power Pages implicit grant flow, open for every change before it is signed. It is written by hand and without a token library, so
/// a test does not trust the code it tests.
/// </summary>
public sealed class PortalToken
{
    private readonly RSA _key;

    internal PortalToken(RSA key, string issuer, string clientId, PortalContact contact, string nonce, Guid portalId, DateTimeOffset now, TimeSpan lifetime)
    {
        _key = key;
        var issued = now.ToUnixTimeSeconds();
        // Exactly the header and claims, in number, name and type, that a real site sends. There is no "kid" and no "jti".
        Header = new JsonObject { ["typ"] = "JWT", ["alg"] = "RS256", ["nonce"] = nonce };
        Claims = new JsonObject
        {
            ["sub"] = contact.Id.ToString("D"),
            ["preferred_username"] = contact.UserName,
            ["phone_number"] = contact.Phone,
            ["given_name"] = contact.GivenName,
            ["family_name"] = contact.FamilyName,
            ["email"] = contact.Email,
            ["lp_sdes"] = new JsonArray(new JsonObject
            {
                ["type"] = "ctmrinfo",
                ["info"] = new JsonObject
                {
                    ["cstatus"] = null, ["ctype"] = "contact", ["customerId"] = contact.Id.ToString("D"), ["balance"] = null, ["socialId"] = null, ["imei"] = "",
                    ["userName"] = contact.UserName, ["companySize"] = null, ["accountName"] = null, ["role"] = null, ["lastPaymentDate"] = NoDate(), ["registrationDate"] = NoDate(),
                },
            }),
            ["scp"] = portalId.ToString("D"),
            ["iss"] = issuer,
            ["aud"] = clientId,
            ["appid"] = clientId,
            ["iat"] = issued,
            ["nbf"] = issued,
            ["exp"] = issued + (long)lifetime.TotalSeconds,
        };

        static JsonObject NoDate() => new() { ["day"] = 0, ["month"] = 0, ["year"] = 0 };
    }

    /// <summary>The header. Change it before <see cref="Sign()"/>.</summary>
    public JsonObject Header { get; }

    /// <summary>The claims. Change them before <see cref="Sign()"/>.</summary>
    public JsonObject Claims { get; }

    /// <summary>Changes the token and returns it.</summary>
    public PortalToken With(Action<PortalToken> change)
    {
        change(this);
        return this;
    }

    /// <summary>The token, signed with the key of the portal.</summary>
    public string Sign() => Sign(_key);

    /// <summary>The token, signed with another key, hash or padding. The header is not changed to fit.</summary>
    public string Sign(RSA key, HashAlgorithmName? hash = null, RSASignaturePadding? padding = null) =>
        Seal(Header.ToJsonString(), Claims.ToJsonString(), data => key.SignData(data, hash ?? HashAlgorithmName.SHA256, padding ?? RSASignaturePadding.Pkcs1));

    /// <summary>The token with any text as header and claims, for JSON that <see cref="JsonObject"/> cannot hold, such as the same claim twice.</summary>
    public string SignText(string header, string claims) => Seal(header, claims, data => _key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    internal static string Seal(string header, string claims, Func<byte[], byte[]> sign)
    {
        var text = $"{Base64(Encoding.UTF8.GetBytes(header))}.{Base64(Encoding.UTF8.GetBytes(claims))}";
        return $"{text}.{Base64(sign(Encoding.ASCII.GetBytes(text)))}";
    }

    internal static string Base64(byte[] data) => System.Buffers.Text.Base64Url.EncodeToString(data);
}

/// <summary>The person a token is about.</summary>
/// <param name="Id">ID of the contact.</param>
/// <param name="GivenName">First name.</param>
/// <param name="FamilyName">Last name.</param>
/// <param name="Email">Email address.</param>
/// <param name="UserName">User name.</param>
/// <param name="Phone">Telephone number.</param>
public sealed record PortalContact(Guid Id, string GivenName = "Test", string FamilyName = "Contact", string Email = "contact@example.test", string UserName = "contact", string Phone = "");

/// <summary>A token that a server must refuse.</summary>
/// <param name="Name">What is wrong with it.</param>
/// <param name="Text">The token.</param>
public sealed record HostileToken(string Name, string Text)
{
    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>One signing key of a portal with its certificate.</summary>
public sealed class PortalKey : IDisposable
{
    /// <summary>Creates a key.</summary>
    /// <param name="bits">Size of the key.</param>
    public PortalKey(int bits = 2048) => Rsa = RSA.Create(bits);

    /// <summary>The key pair.</summary>
    public RSA Rsa { get; }

    /// <summary>The public key as the portal publishes it and as Portaqor's configuration takes it.</summary>
    public string PublicPem => Rsa.ExportSubjectPublicKeyInfoPem();

    /// <summary>A self-signed certificate without the private key.</summary>
    public string CertificatePem(TimeSpan? lifetime = null)
    {
        var request = new CertificateRequest("CN=portal.test", Rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now + (lifetime ?? TimeSpan.FromDays(365)));
        return certificate.ExportCertificatePem();
    }

    /// <inheritdoc />
    public void Dispose() => Rsa.Dispose();
}
