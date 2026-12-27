using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Portaqor.Files;

/// <summary>Names of files from pages and from Dataverse. Neither is trusted.</summary>
internal static class FileNames
{
    private const int MaxLength = 200;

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
        var text = new StringBuilder(name.Length);
        // An incomplete surrogate pair arrives here as U+FFFD.
        foreach (var rune in name.AsSpan(name.LastIndexOfAny(['/', '\\']) + 1).EnumerateRunes())
        {
            if (IsHarmless(rune)) text.Append(rune);
        }

        var clean = Shorten(text.ToString().TrimStart().TrimEnd(' ', '.'));
        if (string.IsNullOrEmpty(clean)) return null;
        // A cut just before the extension can itself leave a device name.
        var first = clean.IndexOf('.');
        return Devices.Contains((first < 0 ? clean : clean[..first]).TrimEnd()) ? Shorten("_" + clean) : clean;
    }

    private static string? Shorten(string name)
    {
        if (name.Length <= MaxLength) return name;
        // Dropping a long extension could make an earlier one pass an upload rule.
        var dot = name.LastIndexOf('.');
        var extension = dot < 0 ? "" : name[dot..];
        var end = MaxLength - extension.Length;
        if (end <= 0) return null;
        if (char.IsHighSurrogate(name[end - 1])) end--;
        return name[..end].TrimEnd(' ') + extension;
    }

    private static bool IsHarmless(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && !(rune.IsAscii && "<>:\"|?*".Contains((char)rune.Value));
}
