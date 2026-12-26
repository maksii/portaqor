using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Portaqor.Rift;

/// <summary>The signature of Standard Webhooks, for both directions.</summary>
internal static class WebhookSignature
{
    public const string IdHeader = "webhook-id";
    public const string TimestampHeader = "webhook-timestamp";
    public const string SignatureHeader = "webhook-signature";

    private const string SecretPrefix = "whsec_";
    private const string Version = "v1,";

    /// <summary>The header value: one signature for each secret, so a receiver can change to the new secret at any time.</summary>
    public static string Sign(IReadOnlyList<string> secrets, string id, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Prefix(id, timestamp.ToString(CultureInfo.InvariantCulture));
        var signatures = new List<string>(secrets.Count);
        foreach (var secret in secrets) signatures.Add(Version + Convert.ToBase64String(Compute(Key(secret), prefix, body)));
        return string.Join(' ', signatures);
    }

    /// <summary>The signed text in front of the body.</summary>
    public static byte[] Prefix(string id, string timestamp) => Encoding.UTF8.GetBytes($"{id}.{timestamp}.");

    public static byte[] Key(string secret) => Convert.FromBase64String(secret[SecretPrefix.Length..]);

    public static byte[] Compute(byte[] key, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hash.AppendData(prefix);
        hash.AppendData(body);
        return hash.GetHashAndReset();
    }

    /// <summary>The signatures of version 1 in a header. Everything else in the list is left out.</summary>
    public static List<byte[]> Read(string header)
    {
        var signatures = new List<byte[]>();
        foreach (var entry in header.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var signature = new byte[32];
            if (entry.StartsWith(Version, StringComparison.Ordinal) && Convert.TryFromBase64String(entry[Version.Length..], signature, out var length) && length == signature.Length)
                signatures.Add(signature);
        }

        return signatures;
    }
}
