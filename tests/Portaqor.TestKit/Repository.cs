namespace Portaqor.TestKit;

/// <summary>Finds files of the repository from a running test.</summary>
public static class Repository
{
    /// <summary>The root folder: the first one above the test assembly that holds <c>Portaqor.slnx</c>.</summary>
    public static string Root { get; } = Above().FirstOrDefault(folder => File.Exists(Path.Combine(folder, "Portaqor.slnx")))
        ?? throw new InvalidOperationException($"Portaqor.slnx was not found above {AppContext.BaseDirectory}.");

    /// <summary>A path below the root.</summary>
    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>A file below the root or a folder above it, so that a second working copy inside the first finds its tools.</summary>
    internal static string? FindAbove(string relative) => Above().Select(folder => Path.Combine(folder, relative)).FirstOrDefault(File.Exists);

    private static IEnumerable<string> Above()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent) yield return folder.FullName;
    }
}
