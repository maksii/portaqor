namespace Portaqor.Definitions;

/// <summary>
/// U+0000 is valid in JSON, but PostgreSQL cannot store it. A call would then fail after its work was done, so it is refused in
/// input and replaced in everything that is stored.
/// </summary>
internal static class NullCharacters
{
    /// <summary>True when valid JSON contains U+0000, which is possible only as an escape inside a string.</summary>
    public static bool Contain(ReadOnlySpan<byte> json) => Find(json) >= 0;

    /// <summary>Replaces U+0000 by U+FFFD in place. Both escapes have the same length.</summary>
    public static byte[] Replace(byte[] json)
    {
        for (var start = 0; Find(json.AsSpan(start)) is >= 0 and var found; start += found + 6) "FFFD"u8.CopyTo(json.AsSpan(start + found + 2));
        return json;
    }

    /// <summary>Position of the backslash. A backslash that is itself escaped starts nothing.</summary>
    private static int Find(ReadOnlySpan<byte> json)
    {
        for (var position = 0; json[position..].IndexOf((byte)'\\') is >= 0 and var next; position += 2)
        {
            position += next;
            if (json[(position + 1)..].StartsWith("u0000"u8)) return position;
        }

        return -1;
    }
}
