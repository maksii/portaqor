using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace Portaqor.TestKit;

/// <summary>
/// A built host that runs as its own process, for tests with two instances, a crash or a pause. Everything it prints is kept.
/// </summary>
public sealed partial class ProductProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Lazy<Task> _cleanup;
    private readonly List<string> _output = [];
    private readonly string _name;
    private bool _frozen;

    private ProductProcess(Process process, string name, Uri url)
    {
        _process = process;
        _cleanup = new(DisposeCoreAsync);
        _name = name;
        Url = url;
    }

    /// <summary>Address of the host.</summary>
    public Uri Url { get; }

    /// <summary>Process ID.</summary>
    public int Id => _process.Id;

    /// <summary>True after the process ended.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Exit code after the end.</summary>
    public int ExitCode => _process.ExitCode;

    /// <summary>All lines from standard output and standard error so far.</summary>
    public IReadOnlyList<string> Output
    {
        get
        {
            lock (_output) return [.. _output];
        }
    }

    /// <summary>
    /// Starts a host and waits until it answers.
    /// </summary>
    /// <param name="assembly">Path of the built or published <c>.dll</c>, or of an executable.</param>
    /// <param name="configuration">Settings, with <c>:</c> or <c>__</c> between the parts of a name. They are passed as environment variables, so secrets do not appear in the process list.</param>
    /// <param name="arguments">Arguments for the host, for example a maintenance command.</param>
    /// <param name="ready">Path that answers 2xx when the host is ready. Null returns at once, for commands that end by themselves.</param>
    /// <param name="name">Name in messages.</param>
    /// <param name="port">Port of the host. Default: a free one.</param>
    /// <param name="within">Longest wait. Default: 60 seconds.</param>
    public static Task<ProductProcess> StartAsync(string assembly, IReadOnlyDictionary<string, string?>? configuration = null, IEnumerable<string>? arguments = null,
        string? ready = "/health/ready", string name = "host", int? port = null, TimeSpan? within = null) =>
        StartAsync(port is { } known ? () => known : FreePort.Next, port is null ? 5 : 1, assembly, configuration, [.. arguments ?? []], ready, name, within);

    /// <summary>Another program can take a port between the choice and the start. The host then ends at once, and another port is tried.</summary>
    internal static async Task<ProductProcess> StartAsync(Func<int> choosePort, int attempts, string assembly, IReadOnlyDictionary<string, string?>? configuration,
        IReadOnlyList<string> arguments, string? ready, string name, TimeSpan? within)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await StartOnceAsync(assembly, configuration, arguments, ready, name, choosePort(), within);
            }
            catch (PortTakenException) when (attempt < attempts)
            {
            }
        }
    }

    private static async Task<ProductProcess> StartOnceAsync(string assembly, IReadOnlyDictionary<string, string?>? configuration, IReadOnlyList<string> arguments,
        string? ready, string name, int port, TimeSpan? within)
    {
        var path = Path.GetFullPath(assembly);
        if (!File.Exists(path)) throw new FileNotFoundException($"Build the host first: {path}");
        var url = new Uri($"http://127.0.0.1:{port}");
        var isLibrary = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(isLibrary ? "dotnet" : path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // No product process survives a test run that is stopped.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) start.KillOnParentExit = true;
        if (isLibrary) start.ArgumentList.Add(path);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_URLS"] = url.ToString().TrimEnd('/');
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
            if (value is null) start.Environment.Remove(key.Replace(":", "__", StringComparison.Ordinal));
            else start.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;

        if (OperatingSystem.IsWindows())
        {
            // Its own group, so that a stop signal does not reach the test runner.
            start.CreateNewProcessGroup = true;
            EnsureConsole();
        }
        var product = new ProductProcess(new Process { StartInfo = start }, name, url);
        product._process.OutputDataReceived += (_, line) => product.Keep(line.Data);
        product._process.ErrorDataReceived += (_, line) => product.Keep(line.Data);
        var started = false;
        try
        {
            started = product._process.Start();
            product._process.BeginOutputReadLine();
            product._process.BeginErrorReadLine();
            if (ready is not null) await product.WaitUntilReadyAsync(ready, within);
            return product;
        }
        catch (Exception error)
        {
            try
            {
                if (started) await product.DisposeAsync();
                else product._process.Dispose();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(error, cleanup);
            }
            // Somewhere in the output, not always in the last lines that the message has.
            if (product.Output.Any(line => line.Contains("address already in use", StringComparison.Ordinal))) throw new PortTakenException(error);
            throw;
        }
    }

    private sealed class PortTakenException(Exception error) : Exception(error.Message, error);

    private void Keep(string? line)
    {
        if (line is null) return;
        lock (_output) _output.Add(line);
    }

    /// <summary>Waits until a path answers 2xx.</summary>
    public async Task WaitUntilReadyAsync(string path = "/health/ready", TimeSpan? within = null)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = Url, Timeout = TimeSpan.FromSeconds(5) };
        var limit = within ?? TimeSpan.FromSeconds(60);
        var last = "no answer";
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < limit; await Task.Delay(50))
        {
            if (_process.HasExited)
            {
                // The last lines arrive a little later than the end.
                await _process.WaitForExitAsync();
                Assert.Fail($"{_name} ended with {_process.ExitCode} before it was ready.{Tail()}");
            }

            try
            {
                using var response = await client.GetAsync(path);
                if (response.IsSuccessStatusCode) return;
                last = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                last = error.Message;
            }
        }
        Assert.Fail($"{_name} was not ready within {limit.TotalSeconds:0} s. Last answer: {last}{Tail()}");
    }

    /// <summary>Waits for a line of output that contains a text, and returns it.</summary>
    public async Task<string> WaitForLineAsync(string text, TimeSpan? within = null)
    {
        await Eventually.TrueAsync(() => Output.Any(line => line.Contains(text, StringComparison.Ordinal)) || HasExited, within, $"\"{text}\" from {_name}");
        await Task.Delay(HasExited ? 100 : 0);
        return Output.FirstOrDefault(line => line.Contains(text, StringComparison.Ordinal)) ?? throw new InvalidOperationException($"{_name} ended without \"{text}\".{Tail()}");
    }

    /// <summary>Asks the host to stop, as Docker and Kubernetes do, and returns its exit code. SIGTERM, on Windows Ctrl+Break.</summary>
    public async Task<int> StopAsync(TimeSpan? within = null)
    {
        SignalStop();
        return await WaitForExitAsync(within);
    }

    /// <summary>Sends the stop signal and returns at once, to watch what the host still does.</summary>
    public void SignalStop()
    {
        if (_process.HasExited) return;
        if (!OperatingSystem.IsWindows()) _process.SafeHandle.Signal(PosixSignal.SIGTERM);
        else if (!GenerateConsoleCtrlEvent(CtrlBreak, (uint)_process.Id)) throw new InvalidOperationException($"Ctrl+Break was refused: {Marshal.GetLastPInvokeErrorMessage()}");
    }

    /// <summary>Waits for the end and returns the exit code.</summary>
    public async Task<int> WaitForExitAsync(TimeSpan? within = null)
    {
        using var limit = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(60));
        try
        {
            await _process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"{_name} did not end in time.{Tail()}");
        }
        return _process.ExitCode;
    }

    /// <summary>Ends the process at once, as a crash or a power failure does. Nothing in it runs any more.</summary>
    public async Task KillAsync()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
    }

    /// <summary>Stops the process in the middle of whatever it does, as an overloaded or suspended machine does. Its connections stay open.</summary>
    public void Freeze()
    {
        if (_frozen) return;
        ProcessFreezer.Freeze(_process);
        _frozen = true;
    }

    /// <summary>Lets a frozen process go on.</summary>
    public void Resume()
    {
        if (!_frozen) return;
        ProcessFreezer.Resume(_process);
        _frozen = false;
    }

    private string Tail() => $"\nLast output:\n{string.Join('\n', Output.TakeLast(40))}";

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(_cleanup.Value);

    // A failed replacement leaves the old host in the caller's list for final cleanup.
    private async Task DisposeCoreAsync()
    {
        try
        {
            await KillAsync();
        }
        finally
        {
            _process.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------------------ Windows

    private const uint CtrlBreak = 1;

    /// <summary>
    /// Ctrl+Break reaches only processes on the same console. A test runner without one, for example inside an editor, gets a hidden console first.
    /// </summary>
    private static void EnsureConsole()
    {
        if (GetConsoleCP() == 0 && AllocConsole()) ShowWindow(GetConsoleWindow(), 0);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint signal, uint processGroup);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllocConsole();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleCP();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
}
