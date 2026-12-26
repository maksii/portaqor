using System.Security.Cryptography;

namespace Portaqor.Calls;

/// <summary>The short number that a page shows and staff search for.</summary>
internal static class Reference
{
    // Crockford's Base32: no I, L, O and U, which people confuse.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>Forty random bits as <c>XXXX-XXXX</c>.</summary>
    public static string New() => RandomNumberGenerator.GetString(Alphabet, 4) + "-" + RandomNumberGenerator.GetString(Alphabet, 4);
}
