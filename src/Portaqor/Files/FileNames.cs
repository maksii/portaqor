using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Portaqor.Files;

/// <summary>Names of files from pages and from Dataverse. Neither is trusted.</summary>
internal static class FileNames
{
    private const int MaxLength = 200;
    private static readonly char[] Trailing = [' ', '.'];

    // Windows opens a device for these, whatever the extension is.
    private static readonly FrozenSet<string> Devices = FrozenSet.ToFrozenSet(
        ["CON", "PRN", "AUX", "NUL", .. "123456789¹²³".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>In lower case and with the dot. Empty when there is none.</summary>
    public static string Extension(string name) => name.LastIndexOf('.') is >= 0 and var dot ? name[dot..].ToLowerInvariant() : "";

    /// <summary>
    /// The last part of a path without characters that are invisible, change the direction of the text or mean something to a file
    /// system. The extension survives the cut to 200 characters. Null when nothing is left or the extension alone is too long.
    /// </summary>
    public static string? Clean(string name)
    {
        var start = name.AsSpan().LastIndexOfAny('/', '\\') + 1;
        var leaf = name.AsSpan(start);
        StringBuilder? text = null;
        var offset = 0;
        // An incomplete surrogate pair arrives here as U+FFFD. Ordinary names need no copy.
        foreach (var rune in leaf.EnumerateRunes())
        {
            var keep = IsHarmless(rune);
            if (text is null && (!keep || rune == Rune.ReplacementChar))
                text = new StringBuilder(leaf.Length).Append(leaf[..offset]);
            if (text is not null && keep) text.Append(rune);
            offset += rune.Utf16SequenceLength;
        }

        var clean = Shorten((text?.ToString() ?? name[start..]).TrimStart().TrimEnd(Trailing));
        if (string.IsNullOrEmpty(clean)) return null;
        // A cut just before the extension can itself leave a device name.
        var first = clean.IndexOf('.');
        var stem = (first < 0 ? clean.AsSpan() : clean.AsSpan(0, first)).TrimEnd();
        return stem.Length is 3 or 4 && Devices.Contains(stem.ToString()) ? Shorten("_" + clean) : clean;
    }

    private static string? Shorten(string name)
    {
        if (name.Length <= MaxLength) return name;
        // Dropping a long extension could make an earlier one pass an upload rule.
        var dot = name.LastIndexOf('.');
        var extension = dot < 0 ? ReadOnlySpan<char>.Empty : name.AsSpan(dot);
        var end = MaxLength - extension.Length;
        if (end <= 0) return null;
        if (char.IsHighSurrogate(name[end - 1])) end--;
        return string.Concat(name.AsSpan(0, end).TrimEnd(' '), extension);
    }

    private static bool IsHarmless(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && !(rune.IsAscii && "<>:\"|?*".Contains((char)rune.Value));
}
