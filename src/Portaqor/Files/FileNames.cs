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
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>In lower case and with the dot. Empty when there is none.</summary>
    public static string Extension(string name) => name.LastIndexOf('.') is >= 0 and var dot ? name[dot..].ToLowerInvariant() : "";

    /// <summary>
    /// The last part of a path without characters that are invisible, change the direction of the text or mean something to a file
    /// system. The extension survives the cut to 200 characters. Null when nothing is left.
    /// </summary>
    public static string? Clean(string name)
    {
        var text = new StringBuilder(name.Length);
        // An incomplete surrogate pair arrives here as U+FFFD.
        foreach (var rune in name.AsSpan(name.LastIndexOfAny(['/', '\\']) + 1).EnumerateRunes())
        {
            if (IsHarmless(rune)) text.Append(rune);
        }

        var clean = text.ToString().TrimStart().TrimEnd(' ', '.');
        if (clean.Length == 0) return null;
        if (Devices.Contains(clean.Split('.')[0].TrimEnd())) clean = "_" + clean;
        if (clean.Length <= MaxLength) return clean;
        var extension = Extension(clean);
        if (extension.Length > 20) extension = "";
        var end = MaxLength - extension.Length;
        if (char.IsHighSurrogate(clean[end - 1])) end--;
        return clean[..end] + extension;
    }

    private static bool IsHarmless(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && !(rune.IsAscii && "<>:\"|?*".Contains((char)rune.Value));
}
