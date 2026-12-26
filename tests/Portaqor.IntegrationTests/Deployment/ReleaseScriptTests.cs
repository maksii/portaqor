using System.Diagnostics;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>The verdict of <c>eng/check.sh</c>. It runs with a stand-in for one of its steps that could not check something.</summary>
public sealed class ReleaseScriptTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-check-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void As_a_release_a_check_that_could_not_run_fails_the_run()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "eng"));
        Directory.CreateDirectory(Path.Combine(_folder, "tests", "browser"));
        File.Copy(Repository.PathOf("eng", "check.sh"), Path.Combine(_folder, "eng", "check.sh"));
        File.WriteAllText(Path.Combine(_folder, "tests", "browser", "run.mjs"), "console.log('Total: 7'); console.log('NOT CHECKED something: a tool is missing.');\n");

        var (code, output) = Check("pages");
        Assert.True(code == 0, output);
        Assert.Contains("Total: 7", output, StringComparison.Ordinal);
        Assert.Contains("not everything was checked", output, StringComparison.Ordinal);

        (code, output) = Check("--release", "pages");
        Assert.True(code != 0, output);
        Assert.Contains("NOT CHECKED something", output, StringComparison.Ordinal);
    }

    private (int Code, string Output) Check(params string[] arguments)
    {
        var start = new ProcessStartInfo(Bash(), ["eng/check.sh", .. arguments]) { WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(2)), "check.sh did not end.");
        return (process.ExitCode, output + errors.Result);
    }

    /// <summary>On Windows the <c>bash</c> of the system folder belongs to another operating system. The one of Git is meant.</summary>
    private static string Bash()
    {
        if (!OperatingSystem.IsWindows()) return "bash";
        using var git = Process.Start(new ProcessStartInfo("git", ["--exec-path"]) { RedirectStandardOutput = true })!;
        var path = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        return Path.GetFullPath(Path.Combine(path, "..", "..", "..", "bin", "bash.exe"));
    }
}
