using System.Text.RegularExpressions;

namespace Portaqor.Pipeline;

/// <summary>
/// Portals replace the client after updating the service. Support the current and previous clients
/// and keep the preview line for upgrades from the frozen baseline.
/// </summary>
internal static partial class ClientVersions
{
    /// <summary>Major and minor version. Corrections change nothing for the service.</summary>
    public const string Current = "1.1";

    /// <inheritdoc cref="Current"/>
    public const string Previous = "1.0";

    public static bool IsSupported(string version)
    {
        if (version.Length > 32 || !Form().IsMatch(version)) return false;
        var release = version.AsSpan(0, version.IndexOf('.', version.IndexOf('.', StringComparison.Ordinal) + 1));
        return release.SequenceEqual(Current) || release.SequenceEqual(Previous) || release.SequenceEqual("0.9");
    }

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Form();
}
