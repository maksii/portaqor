namespace Portaqor.Release;

/// <summary>
/// The programs that are not part of the repository: syft, trivy, cosign and bicep. They are looked for in the folder of
/// <c>PORTAQOR_TOOLS</c>, then in <c>.portaqor/tools/bin</c> above the repository, then on the PATH.
/// <c>eng/README.md</c> says where to get them. Nothing is downloaded here.
/// </summary>
public static class Tools
{
    /// <summary>The path of a program, or null when it is not there.</summary>
    public static string? Find(string root, string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var folders = new[] { Environment.GetEnvironmentVariable("PORTAQOR_TOOLS") }
            .Concat(Repo.Above(root).Select(folder => Path.Combine(folder, ".portaqor", "tools", "bin")))
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        return folders.Where(folder => !string.IsNullOrEmpty(folder)).Select(folder => Path.Combine(folder!, file)).FirstOrDefault(File.Exists);
    }
}
