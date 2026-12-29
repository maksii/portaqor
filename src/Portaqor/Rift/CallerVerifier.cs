using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Rift;

/// <summary>What the credential of an incoming call has proved.</summary>
/// <remarks>
/// <c>SignedPrefix</c>: What was signed in front of the body. Null when the credential is no signature.<br/>
/// <c>MessageId</c>: The signed ID of a Standard Webhooks message.
/// </remarks>
internal sealed record CallerProof(byte[]? SignedPrefix = null, string? MessageId = null);

/// <summary>
/// Checks who sends an incoming call. A caller that is not registered gets the same answer as a wrong credential.
/// The name of a caller is no secret all the same: a caller with a signature is answered only after its body has arrived, and an unknown one at
/// once. Singleton, safe for concurrent use.
/// </summary>
internal sealed class CallerVerifier(CallerTokens tokens, TimeProvider time)
{
    private const int ShortestKey = 32;
    private const string HashPrefix = "sha256:";
    private static readonly string[] NoKey = [HashPrefix + new string('0', 64)];

    /// <summary>Does everything that needs no body: a wrong key costs nothing more. Throws <see cref="CallerRefusedException"/>.</summary>
    /// <remarks><c>caller</c>: Null for one that is not registered.</remarks>
    /// <returns>Checks the body. It throws the same exception.</returns>
    public async ValueTask<Func<ReadOnlyMemory<byte>, CallerProof>> CheckHeadersAsync(CallerDefinition? caller, IHeaderDictionary headers, CancellationToken cancellationToken)
    {
        if (caller is null)
        {
            HasKey("", NoKey);
            throw new CallerRefusedException("The caller is not registered.");
        }

        switch (caller.SignIn.Kind)
        {
            case CallerSignInKind.ApiKey:
                var key = Single(headers, caller.SignIn.Header!) ?? "";
                if (!HasKey(key, caller.Settings.KeyHashes.Values)) throw new CallerRefusedException("The key is missing or wrong.");
                // A hash does not show the length, so this is the first moment to see it.
                if (key.Length < ShortestKey) throw new CallerRefusedException($"The key is the configured one, and has fewer than {ShortestKey} characters. Replace it by a longer one.");
                return _ => new CallerProof();
            case CallerSignInKind.OAuth:
                await tokens.CheckAsync(caller.Name, Single(headers, "Authorization"), cancellationToken);
                return _ => new CallerProof();
            case CallerSignInKind.StandardWebhooks:
                return StandardWebhooks(headers, caller.Settings.Secrets, caller.Settings.SignatureWindow);
            default:
                return Hmac(headers, caller);
        }
    }

    /// <summary>The value of a header that appears exactly once. Of two, another component could have read the other one.</summary>
    public static string? Single(IHeaderDictionary headers, string name) =>
        headers.TryGetValue(name, out var values) && values is [{ Length: > 0 } value] ? value : null;

    private Func<ReadOnlyMemory<byte>, CallerProof> StandardWebhooks(IHeaderDictionary headers, Secret secrets, TimeSpan window)
    {
        if (Single(headers, WebhookSignature.IdHeader) is not { } id || Single(headers, WebhookSignature.TimestampHeader) is not { } timestamp
            || Single(headers, WebhookSignature.SignatureHeader) is not { } signature)
            throw new CallerRefusedException("A header of Standard Webhooks is missing or appears twice.");
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new CallerRefusedException("The timestamp is no number of seconds.");
        CheckAge(DateTimeOffset.FromUnixTimeSeconds(seconds), window);
        var signatures = WebhookSignature.Read(signature);
        if (signatures.Count == 0) throw new CallerRefusedException("No usable Standard Webhooks signature was supplied.");
        var prefix = WebhookSignature.Prefix(id, timestamp);
        return body => IsSigned(secrets.Values.Where(SettingsLoader.IsWebhookSecret).Select(WebhookSignature.Key), prefix, body.Span, signatures) ? new CallerProof(prefix, id)
            : throw new CallerRefusedException("The signature is wrong.");
    }

    private Func<ReadOnlyMemory<byte>, CallerProof> Hmac(IHeaderDictionary headers, CallerDefinition caller)
    {
        // The function of the consumer sees only headers that appear once, so it cannot read an ambiguous one.
        var single = new HeaderDictionary();
        foreach (var (name, values) in headers)
        {
            if (values is [{ Length: > 0 } value]) single[name] = new StringValues(value);
        }

        SignatureParts? parts;
        try
        {
            parts = caller.SignIn.ReadSignature!(single);
        }
        catch (Exception exception)
        {
            // The text can contain a header value, so only the type is logged.
            throw new CallerRefusedException($"The function that reads the signature threw {exception.GetType().Name}.");
        }

        if (parts is null) throw new CallerRefusedException("The signature is missing or malformed.");
        if (parts.Signature.Length != SHA256.HashSizeInBytes) throw new CallerRefusedException("The signature is not one of HMAC-SHA256.");
        var prefix = Encoding.UTF8.GetBytes(parts.SignedPrefix ?? "");
        if (parts.SignedAt is { } at)
        {
            // A time that is not part of the signed text can be anything.
            if (prefix.Length == 0) throw new CallerRefusedException("SignedAt needs a SignedPrefix that contains the time.");
            CheckAge(at, caller.Settings.SignatureWindow);
        }

        var signature = parts.Signature.ToArray();
        return body => IsSigned(caller.Settings.Secrets.Values.Select(Encoding.UTF8.GetBytes), prefix, body.Span, [signature]) ? new CallerProof(prefix)
            : throw new CallerRefusedException("The signature is wrong.");
    }

    private void CheckAge(DateTimeOffset signedAt, TimeSpan window)
    {
        if ((time.GetUtcNow() - signedAt).Duration() > window) throw new CallerRefusedException($"The time of the message is more than {window:c} away.");
    }

    /// <summary>Compares everything with everything, so the time says nothing about which part was right.</summary>
    private static bool IsSigned(IEnumerable<byte[]> keys, byte[] prefix, ReadOnlySpan<byte> body, List<byte[]> signatures)
    {
        var isSigned = false;
        foreach (var key in keys)
        {
            var expected = WebhookSignature.Compute(key, prefix, body);
            foreach (var signature in signatures) isSigned |= CryptographicOperations.FixedTimeEquals(expected, signature);
        }

        return isSigned;
    }

    private static bool HasKey(string value, IReadOnlyList<string> hashes)
    {
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var expected = new byte[SHA256.HashSizeInBytes];
        var hasKey = false;
        foreach (var hash in hashes)
        {
            // A hash that was replaced while the service runs has not been checked at startup.
            if (hash.StartsWith(HashPrefix, StringComparison.Ordinal) && Convert.FromHexString(hash.AsSpan(HashPrefix.Length), expected, out _, out var length) is OperationStatus.Done && length == expected.Length)
                hasKey |= CryptographicOperations.FixedTimeEquals(actual, expected);
        }

        return hasKey;
    }
}
