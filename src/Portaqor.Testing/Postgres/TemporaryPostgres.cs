using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Portaqor.Testing;

/// <summary>
/// A PostgreSQL server for the life of this process: a cluster in a temporary folder that the programs of an installed PostgreSQL run, or a container.
/// It ends and is removed with <see cref="DisposeAsync"/>, with this process, and also when this process is killed.
/// </summary>
/// <remarks>It uses no library, because the package with the local start has none either.</remarks>
internal sealed class TemporaryPostgres : IAsyncDisposable
{
    /// <summary>The oldest version that Portaqor supports.</summary>
    private const int OldestVersion = 16;

    private const string Image = "postgres:18-alpine";

    /// <summary>The content does not survive, so nothing has to reach the disk.</summary>
    private static readonly string[] Settings =
        ["max_connections=300", "shared_buffers=64MB", "timezone=UTC", "fsync=off", "synchronous_commit=off", "full_page_writes=off"];

    /// <summary>
    /// Waits for the server and ends it when the input closes. The input belongs to this process, so the system closes it however this process ends. The
    /// signals of a terminal go to the whole group and must not end the shell before the server. Neither must a message that nobody reads any more.
    /// </summary>
    private const string Supervise = """
        server=$!
        { cat <&3; kill -INT $server; } >/dev/null 2>&1 &
        watcher=$!
        wait $server
        code=$?
        kill -KILL $watcher
        """;

    private const string RunCluster = $$"""
        trap '' INT TERM HUP PIPE
        exec 3<&0
        programs=$1 folder=$2
        shift 2
        if "$programs/initdb" -D "$folder/data" -U postgres --pwfile="$folder/password" -A scram-sha-256 -E UTF8 --locale=C --no-sync --no-instructions >&2; then
          rm "$folder/password"
          "$programs/postgres" -D "$folder/data" "$@" 3<&- &
          {{Supervise}}
        else
          code=1
        fi
        rm -rf "$folder"
        exit $code
        """;

    private const string RunContainer = $$"""
        trap '' INT TERM HUP PIPE
        exec 3<&0
        docker-entrypoint.sh postgres "$@" 3<&- &
        {{Supervise}}
        exit $code
        """;

    private readonly Func<Task> _stop;
    private int _isStopped;

    private TemporaryPostgres(string connectionString, string description, Func<Task> stop)
    {
        ConnectionString = connectionString;
        Description = description;
        _stop = stop;
        AppDomain.CurrentDomain.ProcessExit += Exit;
    }

    /// <summary>For the administrator <c>postgres</c> and the database of the same name.</summary>
    public string ConnectionString { get; }

    /// <summary>What runs, such as <c>PostgreSQL 18 of /usr/lib/postgresql/18/bin</c>.</summary>
    public string Description { get; }

    /// <summary>Starts a server.</summary>
    /// <param name="source">A folder with the programs of PostgreSQL, or the name of an image. Null looks for programs first and then for Docker.</param>
    /// <param name="hint">Ends the message when there is nothing: how to name another source.</param>
    /// <param name="cancellationToken">Ends the start.</param>
    /// <exception cref="InvalidOperationException">Nothing usable was found, or it did not start. The message says what was tried.</exception>
    public static Task<TemporaryPostgres> StartAsync(string? source, string hint, CancellationToken cancellationToken) =>
        StartAsync(source, hint, Folders(), "docker", cancellationToken);

    /// <summary>For tests, which name the places where it looks.</summary>
    internal static async Task<TemporaryPostgres> StartAsync(string? source, string hint, IEnumerable<string> folders, string docker, CancellationToken cancellationToken)
    {
        var tried = new List<string>();
        if (source is null || Directory.Exists(source))
        {
            if (await FindProgramsAsync(source is null ? folders : [source], tried, cancellationToken) is var (folder, version)) return await StartClusterAsync(folder, version, cancellationToken);
            if (source is not null) throw new InvalidOperationException($"PostgreSQL cannot run from '{source}'. {string.Join(' ', tried)}");
        }

        if (await FindDockerAsync(docker, cancellationToken) is not { } problem) return await StartContainerAsync(source ?? Image, cancellationToken);
        tried.Add($"Docker: {problem}");
        throw new InvalidOperationException(
            $"PostgreSQL {OldestVersion} or later is needed, and none was found.{string.Concat(tried.Select(line => $"\n- {line}"))}\n"
            + $"Install PostgreSQL, for example with 'brew install postgresql@18' or 'apt install postgresql', or start Docker. {hint}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isStopped, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= Exit;
        await _stop();
    }

    private void Exit(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _isStopped, 1) == 0) _stop().Wait(TimeSpan.FromSeconds(20));
    }

    // ---- Programs ----

    private static async Task<(string Folder, int Version)?> FindProgramsAsync(IEnumerable<string> folders, List<string> tried, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            tried.Add("Programs: PostgreSQL refuses to run as root. Run this as another user.");
            return null;
        }

        var tooOld = new List<string>();
        (string Folder, int Version)? newest = null;
        foreach (var folder in folders.Distinct())
        {
            if (await VersionAsync(folder, cancellationToken) is not { } version) continue;
            if (version < OldestVersion) tooOld.Add($"version {version} in {folder}");
            // The first one of a version wins, and PATH is first.
            else if (newest is null || version > newest.Value.Version) newest = (Path.GetFullPath(folder), version);
        }

        if (newest is null)
            tried.Add(tooOld.Count > 0 ? $"Programs: only {string.Join(", ", tooOld)}, which is too old." : "Programs: 'initdb' and 'postgres' are neither in PATH nor in a usual folder.");
        return newest;
    }

    private static async Task<int?> VersionAsync(string folder, CancellationToken cancellationToken)
    {
        var postgres = Program(folder, "postgres");
        if (!File.Exists(Program(folder, "initdb")) || !File.Exists(postgres)) return null;
        var (code, output) = await RunAsync(Path.GetFullPath(postgres), ["--version"], cancellationToken);
        // Such as "postgres (PostgreSQL) 18.1 (Homebrew)" or "18beta2".
        var number = output.Split(") ", 2) is [_, var rest] ? new string([.. rest.TakeWhile(char.IsAsciiDigit)]) : "";
        return code == 0 && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;
    }

    internal static IEnumerable<string> Folders()
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) yield return folder;
        // The packages of Linux put only the client into PATH, and Homebrew nothing at all of a version that has its number in the name.
        var usual = OperatingSystem.IsWindows() ? [(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL"), "*", "bin")]
            : OperatingSystem.IsMacOS()
                ? new[] { ("/opt/homebrew/opt", "postgresql*", "bin"), ("/usr/local/opt", "postgresql*", "bin"), ("/Library/PostgreSQL", "*", "bin"), ("/Applications/Postgres.app/Contents/Versions", "*", "bin") }
                : [("/usr/lib/postgresql", "*", "bin"), ("/usr", "pgsql-*", "bin"), ("/usr/libexec", "postgresql*", ""), ("/usr/local", "pgsql*", "bin")];
        foreach (var (root, pattern, last) in usual)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var folder in Directory.EnumerateDirectories(root, pattern)) yield return Path.Combine(folder, last);
        }
    }

    private static string Program(string folder, string name) => Path.Combine(folder, OperatingSystem.IsWindows() ? $"{name}.exe" : name);

    private static Task<TemporaryPostgres> StartClusterAsync(string programs, int version, CancellationToken cancellationToken) => StartAsync(async (port, password) =>
    {
        RemoveLeftovers(programs);
        // Only this user can read it. The number tells RemoveLeftovers whether its owner still runs.
        var folder = Directory.CreateTempSubdirectory($"portaqor-postgres-{Environment.ProcessId}-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "password"), password, cancellationToken);
            string[] settings = [.. Settings, $"port={port}", "listen_addresses=127.0.0.1", "unix_socket_directories="];
            return OperatingSystem.IsWindows()
                ? await RunOnWindowsAsync(programs, folder, settings, cancellationToken)
                : Run("/bin/sh", ["-c", RunCluster, "sh", programs, folder, .. settings.SelectMany(setting => new[] { "-c", setting })], []);
        }
        catch
        {
            Delete(folder);
            throw;
        }
    }, $"PostgreSQL {version} of {programs}", cancellationToken);

    /// <summary>
    /// The server refuses to run for an administrator, and <c>pg_ctl</c> gives those rights up for it. Nothing notices there that this process was killed,
    /// so the next start ends what is left.
    /// </summary>
    private static async Task<Running> RunOnWindowsAsync(string programs, string folder, string[] settings, CancellationToken cancellationToken)
    {
        var data = Path.Combine(folder, "data");
        var log = Path.Combine(folder, "log");
        await File.WriteAllTextAsync(Path.Combine(folder, "programs"), programs, cancellationToken);
        var (code, output) = await RunAsync(
            Program(programs, "initdb"), ["-D", data, "-U", "postgres", $"--pwfile={Path.Combine(folder, "password")}", "-A", "scram-sha-256", "-E", "UTF8", "--locale=C", "--no-sync"], cancellationToken);
        if (code == 0)
        {
            File.Delete(Path.Combine(folder, "password"));
            await File.AppendAllLinesAsync(Path.Combine(data, "postgresql.conf"), settings.Select(setting => setting.Split('=', 2)).Select(pair => $"{pair[0]} = '{pair[1]}'"), cancellationToken);
            // The log can exist before postmaster.pid. Wait for pg_ctl to confirm startup before checking for an early exit.
            (code, output) = await RunAsync(Program(programs, "pg_ctl"), ["start", "-D", data, "-l", log, "-w"], CancellationToken.None);
        }

        if (code != 0) throw new InvalidOperationException($"PostgreSQL did not start: {output}");

        return new Running(() => !File.Exists(Path.Combine(data, "postmaster.pid")) && File.Exists(log), () => File.Exists(log) ? File.ReadAllText(log) : "", () => StopOnWindowsAsync(programs, folder));
    }

    private static async Task StopOnWindowsAsync(string programs, string folder)
    {
        await RunAsync(Program(programs, "pg_ctl"), ["stop", "-D", Path.Combine(folder, "data"), "-m", "immediate", "-w"], CancellationToken.None);
        Delete(folder);
    }

    /// <summary>
    /// Clusters of processes that were killed together with everything that they had started. On Windows also those of a process that was killed alone.
    /// </summary>
    private static void RemoveLeftovers(string programs)
    {
        foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), "portaqor-postgres-*"))
        {
            if (!int.TryParse(Path.GetFileName(folder).Split('-')[2], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || IsRunning(owner)) continue;
            try
            {
                var marker = Path.Combine(folder, "programs");
                var server = Path.Combine(folder, "data", "postmaster.pid");
                if (!File.Exists(server) || !int.TryParse(File.ReadLines(server).FirstOrDefault(), out var id) || !IsRunning(id)) Delete(folder);
                // Only run the selected installation. A temporary file must never name a program to execute.
                else if (OperatingSystem.IsWindows() && File.Exists(marker) && File.ReadAllText(marker).Equals(programs, StringComparison.OrdinalIgnoreCase))
                    StopOnWindowsAsync(programs, folder).Wait(TimeSpan.FromSeconds(20));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // It belongs to another user, or its own shell removes it at this moment.
            }
        }

        static bool IsRunning(int id)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    private static void Delete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A virus scanner can hold a file for a moment. The folder is temporary anyway.
        }
    }

    // ---- Docker ----

    /// <summary>Null when it can be used, and otherwise the reason.</summary>
    private static async Task<string?> FindDockerAsync(string docker, CancellationToken cancellationToken)
    {
        try
        {
            var (code, output) = await RunAsync(docker, ["version", "--format", "{{.Server.Version}}"], cancellationToken);
            return code == 0 ? null : $"it does not answer. {output.Trim()}";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return $"the program '{docker}' is not in PATH.";
        }
    }

    private static Task<TemporaryPostgres> StartContainerAsync(string image, CancellationToken cancellationToken) => StartAsync((port, password) => Task.FromResult(Run(
        "docker",
        [
            // The value of the password comes from the environment, because everybody can read the arguments of a program.
            "run", "--rm", "--interactive", "--name", $"portaqor-testing-{Guid.NewGuid():N}", "--env", "POSTGRES_PASSWORD", "--publish", $"127.0.0.1:{port}:5432",
            "--entrypoint", "sh", image, "-c", RunContainer, "sh", .. Settings.SelectMany(setting => new[] { "-c", setting }),
        ],
        new() { ["POSTGRES_PASSWORD"] = password })), $"a container of {image}", cancellationToken);

    // ---- Both ----

    /// <param name="HasEnded">The server is gone, or did not even start.</param>
    /// <param name="Output">What it wrote last.</param>
    /// <param name="StopAsync">Ends it and removes what it leaves.</param>
    private sealed record Running(Func<bool> HasEnded, Func<string> Output, Func<Task> StopAsync);

    private static async Task<TemporaryPostgres> StartAsync(Func<int, string, Task<Running>> run, string description, CancellationToken cancellationToken)
    {
        var attemptsLeft = 3;
        while (true)
        {
            var port = FreePort.Next();
            var password = RandomNumberGenerator.GetHexString(32, lowercase: true);
            var running = await run(port, password);
            try
            {
                // The first start of a container also downloads the image.
                var watch = Stopwatch.StartNew();
                while (!running.HasEnded())
                {
                    if (await AnswersAsync(port, cancellationToken))
                        return new TemporaryPostgres($"Host=127.0.0.1;Port={port};Username=postgres;Password={password};Database=postgres", description, running.StopAsync);
                    if (watch.Elapsed > TimeSpan.FromMinutes(5)) throw new InvalidOperationException($"PostgreSQL does not answer: {description}.\n{running.Output()}");
                    await Task.Delay(20, cancellationToken);
                }
            }
            catch
            {
                await running.StopAsync();
                throw;
            }

            await running.StopAsync();
            // Another program can take the port between the choice and the start.
            attemptsLeft--;
            if (attemptsLeft == 0 || FreePort.IsFree(port)) throw new InvalidOperationException($"PostgreSQL did not start: {description}.\n{running.Output()}");
        }
    }

    /// <summary>Whether a server asks for a password on the port. While it still starts it answers with an error.</summary>
    private static async Task<bool> AnswersAsync(int port, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, limit.Token);
            var parameters = "user\0postgres\0database\0postgres\0\0"u8;
            var message = new byte[8 + parameters.Length];
            BinaryPrimitives.WriteInt32BigEndian(message, message.Length);
            BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), 3 << 16);
            parameters.CopyTo(message.AsSpan(8));
            await client.GetStream().WriteAsync(message, limit.Token);
            var answer = new byte[1];
            return await client.GetStream().ReadAsync(answer, limit.Token) == 1 && answer[0] == 'R';
        }
        catch (Exception exception) when (exception is IOException or SocketException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Starts a program that ends when its input closes.</summary>
    private static Running Run(string program, IEnumerable<string> arguments, Dictionary<string, string> variables)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var (name, value) in variables) start.Environment[name] = value;
        // On macOS the server ends with an error when the language of the system is not set.
        start.Environment["LC_ALL"] = "C";
        var output = new Queue<string>();
        var process = new Process { StartInfo = start };
        process.OutputDataReceived += Keep;
        process.ErrorDataReceived += Keep;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new Running(() => process.HasExited, () =>
        {
            lock (output) return string.Join('\n', output);
        }, async () =>
        {
            process.StandardInput.Close();
            using (process)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                // Not until its output ends: a program that it left behind may still hold that.
                while (!process.HasExited && !limit.IsCancellationRequested) await Task.Delay(10, CancellationToken.None);
            }
        });

        void Keep(object sender, DataReceivedEventArgs line)
        {
            if (line.Data is null) return;
            lock (output)
            {
                output.Enqueue(line.Data);
                if (output.Count > 40) output.Dequeue();
            }
        }
    }

    /// <summary>Runs a program to its end and returns its exit code with everything it wrote.</summary>
    private static async Task<(int Code, string Output)> RunAsync(string program, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = new StringBuilder();
        process.OutputDataReceived += (_, line) => Append(line.Data);
        process.ErrorDataReceived += (_, line) => Append(line.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // Docker Desktop can need this time to wake up. Without it the answer comes at once.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            // Not until the output ends: pg_ctl leaves a server behind that holds it.
            while (!process.HasExited) await Task.Delay(5, limit.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            return (-1, "No answer within a minute.");
        }

        for (var wait = 0; wait < 20 && !HasText(); wait++) await Task.Delay(5, cancellationToken);
        lock (output) return (process.ExitCode, output.ToString());

        void Append(string? line)
        {
            if (line is null) return;
            lock (output) output.AppendLine(line);
        }

        bool HasText()
        {
            lock (output) return output.Length > 0;
        }
    }
}
