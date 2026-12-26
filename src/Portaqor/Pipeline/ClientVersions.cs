using System.Text.RegularExpressions;

namespace Portaqor.Pipeline;

/// <summary>
/// The versions of the browser client that this service answers: its own and the one before, because owners of portals replace the file later
/// than the service. Every release moves both numbers on.
/// </summary>
internal static partial class ClientVersions
{
    /// <summary>Major and minor version. Corrections change nothing for the service.</summary>
    public const string Current = "1.0";

    /// <inheritdoc cref="Current"/>
    public const string Previous = "0.9";

    public static bool IsSupported(string version)
    {
        if (version.Length > 32 || !Form().IsMatch(version)) return false;
        var release = version.AsSpan(0, version.IndexOf('.', version.IndexOf('.', StringComparison.Ordinal) + 1));
        return release.SequenceEqual(Current) || release.SequenceEqual(Previous);
    }

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}
