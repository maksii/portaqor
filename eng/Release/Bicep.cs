namespace Portaqor.Release;

/// <summary>Builds and lints the Azure templates with the standalone Bicep program. Nothing is deployed and nothing signs in.</summary>
public static class Bicep
{
    /// <summary>Every template and parameter file of <c>deploy/</c> builds without an error and without a warning.</summary>
    public static Report Check(string root)
    {
        var report = new Report();
        var files = Repo.Files(root).Where(file => file.StartsWith("deploy/", StringComparison.Ordinal) && (file.EndsWith(".bicep", StringComparison.Ordinal) || file.EndsWith(".bicepparam", StringComparison.Ordinal))).ToList();
        if (files.Count == 0)
        {
            report.NotChecked.Add("deploy/ has no Bicep file.");
            return report;
        }
        if (Tools.Find(root, "bicep") is not { } bicep)
        {
            report.NotChecked.Add($"bicep was not found, so {files.Count} files were not built.");
            return report;
        }
        foreach (var file in files)
        {
            var parameters = file.EndsWith(".bicepparam", StringComparison.Ordinal);
            var result = Repo.Run(bicep, [parameters ? "build-params" : "build", file, "--stdout", "--no-restore"], root);
            // Warnings of the linter are part of the build's output, so this covers the lint too.
            var diagnostics = result.Error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.Contains(" : Warning ", StringComparison.Ordinal) || line.Contains(" : Error ", StringComparison.Ordinal)).ToList();
            report.Problems.AddRange(diagnostics);
            if (result.Code != 0 && diagnostics.Count == 0) report.Problems.Add($"{file}: bicep ended with {result.Code}. {result.Error}");
            if (result.Code == 0 && diagnostics.Count == 0) report.Checked.Add($"{file}: builds without a warning");
        }
        return report;
    }
}
