using System.Diagnostics;

namespace Portaqor.Tool;

/// <summary>A program that ends with this one, also when this one is killed.</summary>
internal sealed class Child : IAsyncDisposable
{
    // The shell holds the other end of a pipe that closes with this program. It lets the program end by itself first.
    private const string Supervise = """
        trap '' INT TERM HUP PIPE
        exec 3<&0
        ( trap - INT TERM HUP PIPE; exec "$@" ) 3<&- </dev/null &
        child=$!
        { cat <&3; exec 3<&-; kill -TERM $child; sleep 10; kill -KILL $child; } >/dev/null 2>&1 &
        watcher=$!
        wait $child
        code=$?
        kill -KILL $watcher
        exit $code
        """;

    private readonly Process _process;

    private Child(Process process) => _process = process;

    /// <summary>The exit code, when it has ended.</summary>
    public Task<int> Ended => field ??= WaitAsync();

    /// <summary>Only search absolute PATH entries. A relative path must be given explicitly.</summary>
    internal static string Command(string program)
    {
        if (Path.GetFileName(program) != program) return Path.GetFullPath(program);
        var file = OperatingSystem.IsWindows() && !Path.HasExtension(program) ? program + ".exe" : program;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var path = Path.Combine(directory, file);
            if (File.Exists(path)) return path;
        }
        throw new DevException($"'{program}' cannot be found in PATH.");
    }

    /// <summary>Its output goes to the terminal of the developer.</summary>
    public static Child Start(string program, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string>? variables = null)
    {
        var command = Command(program);
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo(command, arguments) : new ProcessStartInfo("/bin/sh", ["-c", Supervise, "sh", command, .. arguments]);
        start.WorkingDirectory = folder;
        start.RedirectStandardInput = true;
        foreach (var (name, value) in variables ?? new Dictionary<string, string>()) start.Environment[name] = value;
        try
        {
            return new Child(Process.Start(start)!);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new DevException($"'{program}' cannot be started: {exception.Message}");
        }
    }

    /// <summary>Runs a program to its end.</summary>
    /// <exception cref="DevException">It failed. Its output says why.</exception>
    public static async Task RunAsync(string what, string program, IEnumerable<string> arguments, string folder, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken)
    {
        await using var child = Start(program, arguments, folder, variables);
        if (await child.Ended.WaitAsync(cancellationToken) is not 0 and var code) throw new DevException($"{what} ended with {code}.");
    }

    public async ValueTask DisposeAsync()
    {
        if (OperatingSystem.IsWindows() && !_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.StandardInput.Close();
        await Ended;
        _process.Dispose();
    }

    private async Task<int> WaitAsync()
    {
        // Output goes straight to the terminal, so only process exit needs watching.
        await _process.WaitForExitAsync();
        return _process.ExitCode;
    }
}
