using System.Diagnostics;
using System.Text;

namespace Portaqor.Release;

/// <summary>The repository that is checked, and the programs that the checks run.</summary>
public static class Repo
{
    /// <summary>The first folder, from <paramref name="start"/> upwards, that holds <c>Portaqor.slnx</c>.</summary>
    public static string Root(string? start = null) =>
        Above(start ?? Directory.GetCurrentDirectory()).FirstOrDefault(folder => File.Exists(Path.Combine(folder, "Portaqor.slnx")))
        ?? throw new InvalidOperationException("Portaqor.slnx was not found above the current folder.");

    /// <summary>The folder and all folders above it.</summary>
    public static IEnumerable<string> Above(string start)
    {
        for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent) yield return folder.FullName;
    }

    /// <summary>All files that Git would keep: tracked and new, without ignored ones. Paths relative to the root, with slashes.</summary>
    public static IReadOnlyList<string> Files(string root) =>
        [.. Run("git", ["-c", "core.quotepath=off", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], root)
            .Success().Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(file => File.Exists(Path.Combine(root, file))).Distinct()];

    /// <summary>True when the path is below a folder that no check looks at.</summary>
    public static bool IsBuildOutput(string path) =>
        path.Replace('\\', '/').Split('/').Any(part => part is "bin" or "obj" or "node_modules" or ".git" or "artifacts" or "dist");

    /// <summary>Runs a program and waits for it, at most <paramref name="minutes"/>.</summary>
    public static Result Run(string program, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string>? environment = null, int minutes = 10)
    {
        // npm is a script on Windows, and started by its name it looks for its files in the current folder. Node runs it directly.
        if (program == "npm" && OperatingSystem.IsWindows())
            (program, arguments) = ("node", [Path.Combine(FolderOf("npm") ?? throw new InvalidOperationException("npm is not on the PATH."), "node_modules", "npm", "bin", "npm-cli.js"), .. arguments]);
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
        try
        {
            process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{program} took longer than {minutes} minutes.");
        }
        return new Result(program, process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    /// <summary>True when the program can be started.</summary>
    public static bool Has(string program) => FolderOf(program) is not null;

    private static string? FolderOf(string program)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [""];
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(folder => extensions.Any(extension => File.Exists(Path.Combine(folder, program + extension))));
    }
}

/// <summary>What a program printed and how it ended.</summary>
public sealed record Result(string Program, int Code, string Output, string Error)
{
    /// <summary>The output, or an exception when the program failed.</summary>
    public string Success() => Code == 0 ? Output : throw new InvalidOperationException($"{Program} ended with {Code}.\n{Output}\n{Error}");
}

/// <summary>What one check found. Any problem fails it. Something that could not be checked is never counted as passed.</summary>
public sealed class Report
{
    /// <summary>Why the check fails.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>What was not checked, and why.</summary>
    public List<string> NotChecked { get; } = [];

    /// <summary>What was looked at.</summary>
    public List<string> Checked { get; } = [];

    /// <summary>Prints the report. The result is the exit code: with <paramref name="strict"/>, something unchecked fails too.</summary>
    public int Print(string name, bool strict, TextWriter? output = null)
    {
        output ??= Console.Out;
        foreach (var line in Checked) output.WriteLine($"  {line}");
        foreach (var line in NotChecked) output.WriteLine($"NOT CHECKED {name}: {line}");
        foreach (var line in Problems) output.WriteLine($"PROBLEM {name}: {line}");
        var failed = Problems.Count > 0 || (strict && NotChecked.Count > 0);
        output.WriteLine($"{name}: {(failed ? "failed" : NotChecked.Count > 0 ? "passed, but not everything was checked" : "passed")}");
        return failed ? 1 : 0;
    }
}
