using System.Text.Json;

namespace Portaqor.Release;

/// <summary>Known vulnerabilities of NuGet and npm packages. An answer that could not be got is a failure, never a pass.</summary>
public static class Vulnerabilities
{
    /// <summary>Asks NuGet and npm about every dependency, also those of tests and tools.</summary>
    public static Report Check(string root)
    {
        var report = new Report();
        var nuget = Repo.Run("dotnet", ["list", "Portaqor.slnx", "package", "--vulnerable", "--include-transitive", "--format", "json", "--output-version", "1"], root);
        ReadNuGet(nuget.Output, nuget.Code, report);
        foreach (var file in Repo.Files(root).Where(file => Path.GetFileName(file) == "package-lock.json"))
        {
            var folder = Path.Combine(root, Path.GetDirectoryName(file)!);
            var audit = Repo.Run("npm", ["audit", "--json"], folder);
            ReadNpm(audit.Output, file, report, audit.Error);
        }
        return report;
    }

    /// <summary>Reads the answer of <c>dotnet list package --vulnerable</c>.</summary>
    public static void ReadNuGet(string answer, int code, Report report)
    {
        JsonDocument content;
        try
        {
            content = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            report.Problems.Add($"NuGet gave no answer that can be read (exit code {code}): {answer.Trim()}");
            return;
        }
        using (content)
        {
            var root = content.RootElement;
            if (code != 0) report.Problems.Add($"dotnet list package ended with {code}.");
            // A source that cannot be reached appears here, and then nothing was checked.
            if (root.TryGetProperty("problems", out var problems))
                foreach (var problem in problems.EnumerateArray()) report.Problems.Add($"NuGet: {problem.GetProperty("text").GetString()}");
            var projects = root.GetProperty("projects").EnumerateArray().ToList();
            if (projects.Count == 0) report.Problems.Add("NuGet checked no project.");
            foreach (var project in projects)
            {
                if (!project.TryGetProperty("frameworks", out var frameworks)) continue;
                foreach (var framework in frameworks.EnumerateArray())
                foreach (var list in new[] { "topLevelPackages", "transitivePackages" })
                {
                    if (!framework.TryGetProperty(list, out var packages)) continue;
                    foreach (var package in packages.EnumerateArray().Where(package => package.TryGetProperty("vulnerabilities", out _)))
                        report.Problems.Add($"{Path.GetFileName(project.GetProperty("path").GetString())}: {package.GetProperty("id").GetString()} {package.GetProperty("resolvedVersion").GetString()} has a known vulnerability.");
                }
            }
            report.Checked.Add($"NuGet: {projects.Count} projects, direct and transitive packages");
        }
    }

    /// <summary>Reads the answer of <c>npm audit --json</c>.</summary>
    public static void ReadNpm(string answer, string file, Report report, string error = "")
    {
        try
        {
            using var content = JsonDocument.Parse(answer);
            var counts = content.RootElement.GetProperty("metadata").GetProperty("vulnerabilities");
            var total = counts.GetProperty("total").GetInt32();
            if (total > 0) report.Problems.Add($"{file}: npm knows {total} vulnerabilities.");
            report.Checked.Add($"{file}: npm audit");
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            report.Problems.Add($"{file}: npm audit gave no answer that can be read: {answer.Trim()} {error.Trim()}");
        }
    }
}
