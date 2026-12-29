extern alias tool;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Xunit;
using DevException = tool::Portaqor.Tool.DevException;
using DevOptions = tool::Portaqor.Tool.DevOptions;
using DevRun = tool::Portaqor.Tool.DevRun;

namespace Portaqor.TestKit.Tests;

/// <summary><c>dotnet portaqor dev</c> as a process, with an application against the simulated portal and Dataverse of the test host.</summary>
public sealed class DevRunTests(ITestOutputHelper output)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Project => Repository.PathOf("tests", "Portaqor.TestKit.Tests", "DevHost");

    public static TheoryData<string> Exits
    {
        get
        {
            var exits = new TheoryData<string> { "portal", "command", "input" };
            if (!OperatingSystem.IsWindows())
            {
                // A Unix signal, the death of the parent alone, and a Linux container.
                exits.Add("terminate");
                exits.Add("kill");
                exits.Add("container");
            }
            return exits;
        }
    }

    [Theory]
    [MemberData(nameof(Exits))]
    public async Task One_command_reaches_ready_and_the_end_of_the_simulator_ends_everything(string end)
    {
        if (end == "container" && !await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        await using var simulator = await PortaqorTestHost.StartAsync(_ => { }, null, Cancel);
        var port = FreePort.Next();
        var log = new StringBuilder();
        var fresh = end == "command" ? Directory.CreateTempSubdirectory("portaqor-fresh-") : null;
        using var program = Start(simulator, port, fresh, log, end switch
        {
            "container" => ["--postgres", "postgres:18-alpine"],
            "command" => ["--simulator-grace", "0"],
            _ => [],
        });
        try
        {
            using var http = new HttpClient();
            var watch = Stopwatch.StartNew();
            while (true)
            {
                lock (log)
                {
                    if (log.ToString().Contains("Ready: ", StringComparison.Ordinal)) break;
                    Assert.False(program.HasExited, log.ToString());
                    Assert.True(watch.Elapsed < TimeSpan.FromMinutes(2), log.ToString());
                }
                await Task.Delay(50, Cancel);
            }

            output.WriteLine($"Ready after {watch.Elapsed}.");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(new Uri($"http://127.0.0.1:{port}/health/ready"), Cancel)).StatusCode);
            // The key and the address of the portal are right, so its contact can sign in.
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/customers/operations/greet") { Content = new StringContent("{}", null, "application/json") };
            request.Headers.Add("Origin", simulator.Portal.Url.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("Portaqor-Client", "1.0.0");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", simulator.Portal.Token(simulator.Dataverse.Contact("Ada")));
            var answer = await http.SendAsync(request, Cancel);
            Assert.Equal("""{"text":"Hello"}""", await answer.Content.ReadAsStringAsync(Cancel));
            var database = JsonSerializer.Deserialize<int>(await http.GetStringAsync(new Uri($"http://127.0.0.1:{port}/database"), Cancel));
            Assert.True(await ListensAsync(database));

            switch (end)
            {
                case "portal" or "container": await simulator.Portal.DisposeAsync(); break;
                case "command": await File.WriteAllTextAsync(Marker(port), "", Cancel); break;
                case "input": program.StandardInput.Close(); break;
                case "terminate": Process.Start("kill", ["-TERM", $"{program.Id}"]).WaitForExit(); break;
                // Only this one, not what it has started.
                default: program.Kill(); break;
            }

            await program.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            if (end != "kill") Assert.True(program.ExitCode == 0, $"{program.ExitCode}: {log}");
            for (watch.Restart(); await ListensAsync(port) || await ListensAsync(database); await Task.Delay(50, Cancel))
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Something still runs.\n{log}");
        }
        finally
        {
            program.StandardInput.Close();
            await program.WaitForExitAsync(CancellationToken.None);
            File.Delete(Marker(port));
            fresh?.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task An_application_that_cannot_start_ends_with_a_reason()
    {
        await using var simulator = await PortaqorTestHost.StartAsync(_ => { }, null, Cancel);
        var log = new StringBuilder();
        using var program = Start(simulator, FreePort.Next(), null, log, "--set", "Portaqor:Site:PermissionModel=None");
        await program.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        Assert.Equal(2, program.ExitCode);
        Assert.Contains("The command 'upgrade' of the application ended with", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_application_that_ends_before_readiness_never_reports_ready()
    {
        await using var simulator = await PortaqorTestHost.StartAsync(_ => { }, null, Cancel);
        var log = new StringBuilder();
        using var program = Start(simulator, FreePort.Next(), null, log, "--set", "Dev:Start=exit");
        await program.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        Assert.Equal(7, program.ExitCode);
        Assert.DoesNotContain("Ready: ", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_killed_run_left_goes_with_the_next_start()
    {
        // No process has the highest number, on any system.
        var left = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"portaqor-dev-{int.MaxValue}-left"));
        var (first, second) = (DevRun.CreateFolder(), DevRun.CreateFolder());
        left.Refresh();
        Assert.Equal((false, true), (left.Exists, Directory.Exists(first)));
        Directory.Delete(first);
        Directory.Delete(second);
    }

    [Fact]
    public void Readiness_and_simulator_lifetime_can_be_set_for_a_project()
    {
        var options = DevOptions.Parse(["--project", Project, "--portal", "https://localhost:1", "--dataverse", "http://localhost:2",
            "--startup-timeout", "12", "--simulator-grace", "0", "--verify-portal-tls"], _ => null);
        Assert.Empty(options.Settings);
        Assert.Equal((TimeSpan.FromSeconds(12), 0, true), (options.StartupTimeout, options.SimulatorGrace, options.VerifyPortalTls));
    }

    [Fact]
    public void Only_a_self_signed_certificate_for_this_loopback_host_can_skip_root_trust()
    {
        using var strict = DevRun.PortalHandler(true);
        Assert.Null(strict.ServerCertificateCustomValidationCallback);
        using var local = DevRun.PortalHandler(false);
        Assert.False(local.AllowAutoRedirect);
        Assert.False(local.UseProxy);
        var check = local.ServerCertificateCustomValidationCallback!;
        using var portal = new HttpRequestMessage(HttpMethod.Get, "https://localhost");
        using var remote = new HttpRequestMessage(HttpMethod.Get, "https://example.org");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.False(chain.Build(certificate));
        const SslPolicyErrors untrusted = SslPolicyErrors.RemoteCertificateChainErrors;
        Assert.True(check(portal, certificate, chain, untrusted));
        Assert.False(check(portal, certificate, chain, untrusted | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(check(remote, certificate, chain, untrusted));
        Assert.False(check(portal, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
        using var expired = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(-1));
        Assert.False(chain.Build(expired));
        Assert.False(check(portal, expired, chain, untrusted));
    }

    [Fact]
    public async Task A_silent_portal_respects_the_configured_startup_limit()
    {
        await using var simulator = await PortaqorTestHost.StartAsync(_ => { }, null, Cancel);
        simulator.Portal.Faults.Always(Reply.After(TimeSpan.FromSeconds(30)));
        var log = new StringBuilder();
        using var program = Start(simulator, FreePort.Next(), null, log, "--startup-timeout", "1");
        await program.WaitForExitAsync(Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        Assert.NotEqual(0, program.ExitCode);
        Assert.Contains("The portal gives no public key", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Addresses_come_from_the_simulator_or_the_command()
    {
        var companion = new Dictionary<string, string> { ["PORT"] = "5001", ["MIRAGE_PORTAL_ORIGIN"] = "http://127.0.0.1:8101", ["MIRAGE_DATAVERSE_ORIGIN"] = "http://127.0.0.1:8110" };
        var options = DevOptions.Parse(["--project", Project, "--portal", "customers", "--set", "Portaqor:Site:X=a=b"], companion.GetValueOrDefault);
        var variables = options.Variables("Host=db", ["/tmp/key.pem"], companion.GetValueOrDefault);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["ConnectionStrings__Portaqor"] = "Host=db", ["Portaqor__Proxy__None"] = "true", ["Portaqor__Dataverse__Url"] = "http://127.0.0.1:8110",
                ["Portaqor__Sites__customers__Issuer"] = "127.0.0.1:8101", ["Portaqor__Sites__customers__Origin"] = "http://127.0.0.1:8101",
                ["Portaqor__Sites__customers__PublicKeys__0"] = "/tmp/key.pem", ["Portaqor__Site__X"] = "a=b", ["ASPNETCORE_URLS"] = "http://127.0.0.1:5001",
                ["DOTNET_ENVIRONMENT"] = "Development", ["AZURE_POD_IDENTITY_AUTHORITY_HOST"] = "http://127.0.0.1:8110",
            }, variables);

        options = DevOptions.Parse(
            ["--project", Project, "--portal", "a=http://localhost:1", "--portal", "b=http://localhost:2", "--dataverse", "http://localhost:3", "--", "node", "start.mjs", "--port"], _ => null);
        Assert.Equal((8100, "a b", "node start.mjs --port"), (options.Port, string.Join(' ', options.Portals.Select(portal => portal.Name)), string.Join(' ', options.Simulator)));
        // What the developer has set stays.
        Assert.DoesNotContain("AZURE_POD_IDENTITY_AUTHORITY_HOST", options.Variables("", ["", ""], name => name == "AZURE_POD_IDENTITY_AUTHORITY_HOST" ? "http://localhost:4" : null).Keys);
    }

    [Theory]
    [InlineData("Name the address of the simulator with --portal", "--dataverse", "http://127.0.0.1:1")]
    [InlineData("Use only an origin", "--portal", "http://127.0.0.1:8101/page", "--dataverse", "http://127.0.0.1:8110")]
    [InlineData("Use only an origin", "--portal", "http://127.0.0.1:8101", "--dataverse", "http://127.0.0.1:8110?value=1")]
    [InlineData("Use only an origin", "--portal", "http://name@127.0.0.1:8101", "--dataverse", "http://127.0.0.1:8110")]
    [InlineData("is another computer", "--portal", "https://portal.example.com", "--dataverse", "http://127.0.0.1:1")]
    [InlineData("each needs its name", "--portal", "http://127.0.0.1:1", "--portal", "b=http://127.0.0.1:2", "--dataverse", "http://127.0.0.1:3")]
    [InlineData("has no address", "--portal", "customers", "--dataverse", "http://127.0.0.1:3")]
    [InlineData("'--sites' is no option", "--sites", "x")]
    [InlineData("--port needs a value", "--port")]
    [InlineData("'x' is no port", "--port", "x")]
    [InlineData("--set needs <key>=<value>", "--set", "x")]
    [InlineData("--startup-timeout needs", "--startup-timeout", "0")]
    [InlineData("--simulator-grace needs", "--simulator-grace", "-1")]
    [InlineData("--verify-portal-tls needs HTTPS", "--verify-portal-tls", "--portal", "http://localhost:1", "--dataverse", "http://localhost:2")]
    public void A_wrong_command_says_what_is_missing(string message, params string[] args) =>
        Assert.Contains(message, Assert.Throws<DevException>(() => DevOptions.Parse([.. args, "--project", Project], _ => null)).Message, StringComparison.Ordinal);

    private static Process Start(PortaqorTestHost simulator, int port, DirectoryInfo? fresh, StringBuilder log, params string[] more)
    {
        Guid Identity(string name) => simulator.Dataverse.Applications.Single(application => application.Name == name).ClientId;
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        var command = Repository.PathOf("tests", "Portaqor.TestKit.Tests", "SampleHost", "bin", folder.Parent!.Name, folder.Name, "SampleHost.dll");
        var start = new ProcessStartInfo("dotnet",
        [
            Path.Combine(AppContext.BaseDirectory, "Portaqor.Tool.dll"), "dev", "--project", Project, "--configuration", folder.Parent!.Name,
            "--set", $"Portaqor:Site:WebsiteId={simulator.Site.WebsiteId}", "--set", $"Portaqor:Site:ClientId={simulator.Portal.ClientId}",
            "--set", $"Dev:Pages={Identity("pages")}", "--set", $"Dev:Jobs={Identity("jobs")}", .. more,
            // Stands for a simulator that the program starts.
            .. fresh is not null ? ["--", "dotnet", command, "wait-for", Marker(port)] : Array.Empty<string>(),
        ]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (fresh is not null) start.Environment["DevHostOutput"] = fresh.FullName;
        // Only the simulated Dataverse can supply an identity for this host.
        start.Environment.Remove("IDENTITY_ENDPOINT");
        start.Environment.Remove("AZURE_POD_IDENTITY_AUTHORITY_HOST");
        start.Environment["MIRAGE_PORTAL_ORIGIN"] = simulator.Portal.Url.AbsoluteUri;
        start.Environment["MIRAGE_DATAVERSE_ORIGIN"] = simulator.Dataverse.Url.AbsoluteUri;
        start.Environment["PORT"] = $"{port}";
        var program = new Process { StartInfo = start };
        program.OutputDataReceived += Keep;
        program.ErrorDataReceived += Keep;
        program.Start();
        program.BeginOutputReadLine();
        program.BeginErrorReadLine();
        return program;

        void Keep(object sender, DataReceivedEventArgs line)
        {
            lock (log) log.AppendLine(line.Data);
        }
    }

    private static string Marker(int port) => Path.Combine(Path.GetTempPath(), $"portaqor-dev-test-{port}");

    private static async Task<bool> ListensAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Cancel);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
