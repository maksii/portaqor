using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Portaqor.Testing;

namespace Portaqor.Tool;

/// <summary>Starts everything in its order, and ends it together.</summary>
internal static class DevRun
{
    /// <summary>Without these, servers of the build go on for minutes after it, and can hold the output that this program reads to its end.</summary>
    private static readonly Dictionary<string, string> NoBuildServers = new()
    {
        ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["UseSharedCompilation"] = "false",
    };

    /// <returns>0 when it was asked to end or the simulator has ended. Otherwise the exit code of the application, or 1.</returns>
    public static async Task<int> RunAsync(DevOptions options)
    {
        using var stop = new CancellationTokenSource();
        using var interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var closed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
        _ = StopWithInputAsync(stop);
        var folder = CreateFolder();
        try
        {
            return await RunAsync(options, folder, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        void Stop(PosixSignalContext context)
        {
            // Without this the program ends here, before the others.
            context.Cancel = true;
            stop.Cancel();
        }
    }

    /// <summary>A folder for the public keys. The number tells the next start whether its owner was killed.</summary>
    internal static string CreateFolder()
    {
        foreach (var left in Directory.EnumerateDirectories(Path.GetTempPath(), "portaqor-dev-*"))
        {
            if (!int.TryParse(Path.GetFileName(left).Split('-')[2], NumberStyles.None, CultureInfo.InvariantCulture, out var owner)) continue;
            try
            {
                using var running = Process.GetProcessById(owner);
            }
            catch (ArgumentException)
            {
                try
                {
                    Directory.Delete(left, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // It belongs to another user, or another start removes it at this moment.
                }
            }
        }

        return Directory.CreateTempSubdirectory($"portaqor-dev-{Environment.ProcessId}-").FullName;
    }

    private static async Task<int> RunAsync(DevOptions options, string folder, CancellationToken cancellationToken)
    {
        // Ended in the opposite order: the application before its database.
        await using var simulator = options.Simulator is [var program, ..] ? Child.Start(program, options.Simulator.Skip(1), Environment.CurrentDirectory) : null;
        var ended = simulator is null ? new TaskCompletionSource<int>().Task : simulator.Ended;
        var target = await BuildAsync(options, cancellationToken);
        var keys = await ReadKeysAsync(options, folder, ended, cancellationToken);
        await using var postgres = await TemporaryPostgres.StartAsync(options.Postgres, "Or name it with --postgres.", cancellationToken);
        Say($"The database is {postgres.Description}. It is deleted at the end.");

        var variables = options.Variables(postgres.ConnectionString, keys, Environment.GetEnvironmentVariable);
        var place = Path.GetDirectoryName(options.Project)!;
        await Child.RunAsync("The command 'upgrade' of the application", "dotnet", [target, "upgrade"], place, variables, cancellationToken);
        await using var host = Child.Start("dotnet", [target], place, variables);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gone = SimulatorGoneAsync(options, watching.Token);
        try
        {
            var ready = WaitUntilReadyAsync(options, watching.Token);
            var first = await Task.WhenAny(host.Ended, ended, gone, ready).WaitAsync(cancellationToken);
            if (first == ready)
            {
                await ready;
                Say($"Ready: {variables["ASPNETCORE_URLS"]}. End it with Ctrl+C.");
                first = await Task.WhenAny(host.Ended, ended, gone).WaitAsync(cancellationToken);
            }
            if (first == host.Ended)
            {
                Say($"The application has ended with {await host.Ended}.");
                return await host.Ended;
            }

            await first;
            Say("The simulator has ended.");
            return first == ended ? await ended : 0;
        }
        finally
        {
            await watching.CancelAsync();
        }
    }

    /// <summary>Builds the project once and returns its program. <c>dotnet run</c> would stand between this program and the application.</summary>
    private static async Task<string> BuildAsync(DevOptions options, CancellationToken cancellationToken)
    {
        // Without an explicit target, -getProperty only evaluates the project. Its output can be missing or stale.
        var start = new ProcessStartInfo(Child.Command("dotnet"), ["build", options.Project, "-c", options.Configuration, "--nologo", "-v", "q", "-target:Build", "-getProperty:TargetPath", "-getProperty:OutputType"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(options.Project)!,
        };
        foreach (var (name, value) in NoBuildServers) start.Environment[name] = value;
        // An answer for programs has no messages, so a failed build is repeated for the developer.
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        string output;
        try
        {
            output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        if (process.ExitCode != 0)
        {
            await Child.RunAsync("The build", "dotnet", ["build", options.Project, "-c", options.Configuration, "--nologo", "-v", "q"], start.WorkingDirectory, NoBuildServers, cancellationToken);
            throw new DevException("The build failed.");
        }

        using var answer = JsonDocument.Parse(output);
        var properties = answer.RootElement.GetProperty("Properties");
        return properties.GetProperty("OutputType").GetString() is "Exe" or "WinExe" ? properties.GetProperty("TargetPath").GetString()!
            : throw new DevException($"{options.Project} is no application. Name it with --project.");
    }

    internal static HttpClientHandler PortalHandler(bool verifyPortalTls)
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        if (!verifyPortalTls) handler.ServerCertificateCustomValidationCallback = CheckPortal;
        return handler;
    }

    // The local simulator may generate its own certificate. Only root trust may be missing.
    private static bool CheckPortal(HttpRequestMessage request, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        request.RequestUri is { IsLoopback: true } && certificate is not null &&
        (errors == SslPolicyErrors.None ||
            errors == SslPolicyErrors.RemoteCertificateChainErrors &&
            chain is { ChainElements.Count: 1, ChainStatus: [{ Status: X509ChainStatusFlags.UntrustedRoot }] } &&
            certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData));

    /// <summary>Takes the public key from each portal as soon as it answers, and writes it where the application reads it.</summary>
    private static async Task<IReadOnlyList<string>> ReadKeysAsync(DevOptions options, string folder, Task<int> simulatorEnded, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(PortalHandler(options.VerifyPortalTls)) { Timeout = TimeSpan.FromSeconds(10) };
        var files = new List<string>();
        foreach (var portal in options.Portals)
        {
            var address = new Uri(portal.Url, "/_services/auth/publickey");
            var key = await WaitForAnswerAsync(http, address, options.StartupTimeout, simulatorEnded, cancellationToken);
            var file = Path.Combine(folder, $"portal-{files.Count}.pem");
            await File.WriteAllTextAsync(file, key, cancellationToken);
            files.Add(file);
        }

        return files;
    }

    private static async Task WaitUntilReadyAsync(DevOptions options, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        var address = new Uri($"http://127.0.0.1:{options.Port}/health/ready");
        await WaitForAnswerAsync(http, address, options.StartupTimeout, null, cancellationToken);
    }

    private static async Task<string> WaitForAnswerAsync(HttpClient http, Uri address, TimeSpan timeout, Task<int>? simulatorEnded, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                if (await AskAsync(http, address, limit.Token) is { } answer && (simulatorEnded is null || answer.Contains("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)))
                    return answer;
                if (simulatorEnded?.IsCompleted == true) throw new DevException($"The simulator ended with {await simulatorEnded} before its portal gave a key.");
                await Task.Delay(200, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DevException(simulatorEnded is null
                ? $"The application is not ready after {timeout.TotalSeconds} seconds. Look at {address}."
                : $"The portal gives no public key at {address}. Is the simulator running?");
        }
    }

    /// <returns>Null without a good answer.</returns>
    private static async Task<string?> AskAsync(HttpClient http, Uri address, CancellationToken cancellationToken)
    {
        try
        {
            using var answer = await http.GetAsync(address, cancellationToken);
            return answer.IsSuccessStatusCode ? await answer.Content.ReadAsStringAsync(cancellationToken) : null;
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Completes when the first portal stays down for the configured grace period.</summary>
    private static async Task SimulatorGoneAsync(DevOptions options, CancellationToken cancellationToken)
    {
        if (options.SimulatorGrace == 0) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var refused = 0;
        while (refused < options.SimulatorGrace)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(options.Portals[0].Url.IdnHost, options.Portals[0].Url.Port, cancellationToken);
                refused = 0;
            }
            catch (SocketException)
            {
                refused++;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    /// <summary>
    /// A simulator that started this program closes its input at its end, also when it is killed. An input that is closed from the beginning says nothing.
    /// </summary>
    private static async Task StopWithInputAsync(CancellationTokenSource stop)
    {
        if (!Console.IsInputRedirected) return;
        await Task.Yield();
        var began = Stopwatch.GetTimestamp();
        using var input = Console.OpenStandardInput();
        await input.CopyToAsync(Stream.Null, CancellationToken.None);
        if (Stopwatch.GetElapsedTime(began) > TimeSpan.FromSeconds(1)) await stop.CancelAsync();
    }

    private static void Say(string text) => Console.WriteLine($"portaqor: {text}");
}
