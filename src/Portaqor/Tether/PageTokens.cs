using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Portaqor.Calls;

namespace Portaqor.Tether;

/// <summary>
/// The token of the next page. It is encrypted, because the cookie inside has values of sort columns, and it is bound to
/// everything that decides what the page shows. It gives no right: the permission filter is computed again for every page. Singleton, safe for
/// concurrent use.
/// </summary>
internal sealed class PageTokens(IDataProtectionProvider protection, TimeProvider time)
{
    private const int LongestToken = 8192;
    private const int ScopeLength = 32;
    private const int HeadLength = ScopeLength + sizeof(int) + sizeof(long);

    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private readonly IDataProtector _protector = protection.CreateProtector("Portaqor.PageToken.v1");

    /// <summary>What a token belongs to.</summary>
    /// <param name="call">Environment, site, originator, operation and input.</param>
    /// <param name="actor">Which connection reads: the unrestricted one sees other rows than the checked one.</param>
    /// <param name="query">Table, order and text of the query do not all count: a filter such as "last 30 days" changes between two pages.</param>
    /// <param name="size">Rows on a page.</param>
    /// <param name="token">The token of this page, which is itself a part of the input.</param>
    public static byte[] ScopeOf(CallState call, string actor, FetchTable query, int size, string? token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, Encoding.UTF8.GetBytes(query.Name));
        foreach (var order in query.Orders) Add(hash, Encoding.UTF8.GetBytes($"{order.Alias}.{order.Column} {(order.Descending ? "desc" : "asc")}"));
        Add(hash, BitConverter.GetBytes(size));
        if (call is { Definition: { } definition, Input: { } input }) Add(hash, definition.Input.HashForPage(input, token));
        var content = hash.GetHashAndReset();
        foreach (var part in (string[])[call.Site.Environment.Name, call.Site.Name, OriginatorText.Of(call), call.Name, actor]) Add(hash, Encoding.UTF8.GetBytes(part));
        Add(hash, content);
        return hash.GetHashAndReset();
    }

    public string Write(byte[] scope, QueryPage page)
    {
        var token = Protect(scope, page.Number, page.Cookie ?? "");
        // Dataverse can also find the page by its number alone, only slower.
        return token.Length <= LongestToken ? token : Protect(scope, page.Number, "");
    }

    /// <summary>Every failure is <see cref="ErrorCode.Invalid"/> and never the first page.</summary>
    public QueryPage Read(byte[] scope, string token, int size)
    {
        if (token.Length > LongestToken) throw Invalid(null);
        byte[] payload;
        try
        {
            payload = _protector.Unprotect(WebEncoders.Base64UrlDecode(token));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw Invalid(exception);
        }

        if (payload.Length < HeadLength || !CryptographicOperations.FixedTimeEquals(payload.AsSpan(0, ScopeLength), scope)) throw Invalid(null);
        var number = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(ScopeLength));
        var age = time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(ScopeLength + sizeof(int))));
        // The clocks of two instances can differ a little.
        if (number < 2 || age > MaxAge || age < -TimeSpan.FromMinutes(5)) throw Invalid(null);
        return new QueryPage(size, number, payload.Length == HeadLength ? null : Encoding.UTF8.GetString(payload.AsSpan(HeadLength)));

        static PortaqorException Invalid(Exception? cause) => new(ErrorCode.Invalid, "The page token is not valid for this call.", cause);
    }

    private string Protect(byte[] scope, int number, string cookie)
    {
        var payload = new byte[HeadLength + Encoding.UTF8.GetByteCount(cookie)];
        scope.CopyTo(payload, 0);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(ScopeLength), number);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(ScopeLength + sizeof(int)), time.GetUtcNow().ToUnixTimeSeconds());
        Encoding.UTF8.GetBytes(cookie, payload.AsSpan(HeadLength));
        return WebEncoders.Base64UrlEncode(_protector.Protect(payload));
    }

    /// <summary>With its length first, so that two different lists of parts never look the same.</summary>
    private static void Add(IncrementalHash hash, ReadOnlySpan<byte> part)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, part.Length);
        hash.AppendData(length);
        hash.AppendData(part);
    }
}
