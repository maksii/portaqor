using System.Text.Json;

namespace Portaqor.Release;

/// <summary>One package of a lock file.</summary>
public sealed record LockedPackage(string Name, string Version, string? Sha512);

/// <summary>Reads <c>packages.lock.json</c>.</summary>
public static class LockFile
{
    /// <summary>All packages of all frameworks, without projects of the repository, sorted and each once.</summary>
    public static IReadOnlyList<LockedPackage> Read(string file)
    {
        using var content = JsonDocument.Parse(File.ReadAllText(file));
        return [.. content.RootElement.GetProperty("dependencies").EnumerateObject()
            .SelectMany(framework => framework.Value.EnumerateObject())
            .Where(package => package.Value.GetProperty("type").GetString() != "Project")
            .Select(package => new LockedPackage(package.Name, package.Value.GetProperty("resolved").GetString()!,
                package.Value.TryGetProperty("contentHash", out var hash) ? hash.GetString() : null))
            .Distinct()
            .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase).ThenBy(package => package.Version, StringComparer.Ordinal)];
    }
}
