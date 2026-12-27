using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>
/// The compose files of <c>deploy</c> as somebody runs them, with images built from this tree: the complete system without a way out, with every
/// feature used and every connection logged, and one host that signs in with certificates. The work inside is done by <c>drive.mjs</c> and by
/// browser tests of the sample pages from containers that share the network of the hosts. <c>PORTAQOR_PACKAGES</c> names a folder of NuGet
/// packages for a build without nuget.org.
/// </summary>
[Collection(ComposeGroup.Name)]
public sealed partial class ComposeTests : IDisposable
{
    private static readonly string Name = (Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "tests").ToLowerInvariant();
    /// <summary>The first digits of the ports: 81, or the next ones when another run or system on the machine has some of them.</summary>
    private static readonly Lazy<string> SelectedPorts = new(() => SelectPorts(Environment.GetEnvironmentVariable("PORTAQOR_TESTS_PORTS"), IsFree));
    private static string Ports => SelectedPorts.Value;
    internal const string ReleasedMirage = "ghcr.io/maksii/paqvilo:1.0.0-slim@sha256:c976b3bbbc3f3be931ab68ac93a09b44506073412be7fe343fe0ad494fe4c7ef";
    private static readonly string Mirage = Environment.GetEnvironmentVariable("SAMPLE_PAQVILO_IMAGE") is { Length: > 0 } image ? image : ReleasedMirage;

    private readonly string _project = $"pq-{Name}-compose-{Guid.NewGuid().ToString("N")[..6]}";
    private readonly string _image = $"pq-{Name}-sample:compose";
    private readonly List<string> _sniffers = [];
    private string[] _files = [];
    /// <summary>Variables of the compose files that a test changes. One test of the collection runs at a time.</summary>
    private static readonly Dictionary<string, string> Overrides = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_offline_system_works_with_every_feature_and_reaches_nothing_outside()
    {
        await RequireAsync();
        _files = ["compose.yml", "compose.offline.yml"];
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade", "client");
        // The log starts before anything of the product, PostgreSQL or the dashboard says a word.
        await ComposeAsync(TimeSpan.FromMinutes(3), "up", "-d", "--wait", "net", "postgres", "dashboard");
        foreach (var service in (string[])["net", "postgres", "dashboard"]) await WatchAsync(service, asWithoutInternet: true);
        await ComposeAsync(TimeSpan.FromMinutes(6), "up", "-d", "--wait");

        Assert.Contains("ok all", await DriveAsync("all"), StringComparison.Ordinal);

        // No way in or out, and one image for the upgrade and both instances, which are not root and write nothing outside their memory.
        Assert.Equal("true", await DockerAsync("network", "inspect", "-f", "{{.Internal}}", $"{_project}_default"));
        Assert.Equal("map[]", await DockerAsync("inspect", "-f", "{{.HostConfig.PortBindings}}", Container("net")));
        var image = await DockerAsync("image", "inspect", "-f", "{{.Id}}", _image);
        foreach (var service in (string[])["upgrade", "host-a", "host-b"])
        {
            Assert.Equal($"{image} 1654 true", await DockerAsync("inspect", "-f", "{{.Image}} {{.Config.User}} {{.HostConfig.ReadonlyRootfs}}", Container(service)));
        }

        // Each portal has a key of its own, also two of one organization, and keeps it over a restart.
        var (customers, partners, field) = (await KeyAsync("customers"), await KeyAsync("partners"), await KeyAsync("field-a"));
        Assert.Equal(3, new HashSet<string> { customers, partners, field }.Count);
        await ComposeAsync(TimeSpan.FromMinutes(3), "restart", "mirage");
        await ComposeAsync(TimeSpan.FromMinutes(3), "up", "-d", "--wait");
        Assert.Equal((customers, partners, field), (await KeyAsync("customers"), await KeyAsync("partners"), await KeyAsync("field-a")));
        Assert.Contains("ok call", await DriveAsync("call"), StringComparison.Ordinal);

        // And the pages of the sample in a browser, from the first visit to a finished import, from inside the same network.
        await BrowseAsync("journey.spec", "import.spec", "work.spec");

        // Every attempt to reach something: the loopback address of a namespace, and the containers of the system.
        var addresses = new Dictionary<string, string>();
        foreach (var service in (string[])["net", "postgres", "dashboard"])
            addresses[service] = await DockerAsync("inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", Container(service));
        bool Inside(string address) => addresses.ContainsValue(address) || (IPAddress.TryParse(address, out var parsed) && IPAddress.IsLoopback(parsed));
        var seen = new List<string>();
        foreach (var sniffer in _sniffers)
        {
            var lines = (await DockerAsync("logs", sniffer)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal("watching", lines.FirstOrDefault());
            seen.AddRange(lines.Skip(1));
        }

        var outside = seen.Select(line => line.Split(' ')).Where(part => part[0] switch
        {
            "dns" => part[1] is not ("postgres" or "dashboard"),
            "tcp" or "udp" or "arp" => !Inside(part[1]),
            _ => true,
        }).Select(part => string.Join(' ', part)).Distinct().ToList();
        Assert.True(outside.Count == 0, $"Something tried to leave: {string.Join(", ", outside)}");
        // The log does see what goes on: the database, and the telemetry that the dashboard receives.
        Assert.Contains($"tcp {addresses["postgres"]} 5432", seen);
        Assert.Contains($"tcp {addresses["dashboard"]} 18889", seen);

        // And it would see an attempt to leave.
        await ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "net", "node", "-e",
            "Promise.allSettled([fetch('http://192.0.2.1'), fetch('http://leak.invalid')]).then(() => process.exit(0))");
        await Eventually.PassesAsync(async () =>
        {
            var log = await DockerAsync("logs", _sniffers[0]);
            Assert.Contains("arp 192.0.2.1", log, StringComparison.Ordinal);
            Assert.Contains("dns leak.invalid", log, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task One_host_signs_in_with_certificates_from_mounted_files()
    {
        await RequireAsync();
        _files = ["compose.yml"];
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade");
        _files = ["compose.single-host.yml"];
        // Besides the host and its proxy there is PostgreSQL and nothing else.
        Assert.Equal(["host", "postgres", "proxy", "upgrade"],
            (await ComposeAsync(TimeSpan.FromMinutes(1), "config", "--services")).Split('\n', StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal));

        _files = ["compose.single-host.yml", "compose.single-host.mirage.yml"];
        // For the crowd at the end, which one contact opens. Set from the start: a second `up` would make new certificates under a proxy that keeps the old.
        (Overrides["REHEARSAL_PER_MINUTE"], Overrides["REHEARSAL_STREAMS_PER_CONTACT"], Overrides["REHEARSAL_STREAMS_PER_INSTANCE"]) = ("100000", "5000", "7000");
        await ComposeAsync(TimeSpan.FromMinutes(6), "up", "-d", "--wait");
        var environment = await DockerAsync("inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", Container("host"));
        Assert.Contains("Sample__SignIn__Method=Certificate", environment, StringComparison.Ordinal);
        Assert.DoesNotContain("IdentityEndpoint", environment, StringComparison.Ordinal);

        // A contact reads with the application of pages, a job with the other one, over the proxy with TLS.
        var output = await DriveAsync("applications", "-v", $"{_project}_certificates:/certificates:ro",
            "-e", "NODE_EXTRA_CA_CERTS=/certificates/tls/tls.crt", "-e", "SAMPLE_BACKEND=https://127.0.0.1:443");
        Assert.Contains("ok applications", output, StringComparison.Ordinal);

        // More tabs than a browser opens connections over HTTP/1.1.
        Assert.Contains("ok tabs", await DriveAsync("tabs", "-v", $"{_project}_certificates:/certificates:ro",
            "-e", "NODE_EXTRA_CA_CERTS=/certificates/tls/tls.crt", "-e", "SAMPLE_BACKEND=https://127.0.0.1:443"), StringComparison.Ordinal);

        // The proxy bears the streams of one instance, and one address cannot keep the others out.
        Assert.Contains("ok crowd", await DriveAsync("crowd", "-v", $"{_project}_certificates:/certificates:ro",
            "-e", "NODE_EXTRA_CA_CERTS=/certificates/tls/tls.crt", "-e", "SAMPLE_BACKEND=https://127.0.0.1:443", "--ulimit", "nofile=65536:65536"), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        Overrides.Clear();
        if (_files.Length == 0) return;
        // Also when the test was cancelled, so nothing stays behind.
        foreach (var sniffer in _sniffers) Run(TimeSpan.FromMinutes(1), "rm", "-f", sniffer);
        Run(TimeSpan.FromMinutes(1), "rm", "-f", $"{_project}-browser");
        Run(TimeSpan.FromMinutes(3), Compose(["down", "-v", "--remove-orphans", "--rmi", "local"]));
        Run(TimeSpan.FromMinutes(1), "image", "rm", _image);
        if (_folder is not null) Directory.Delete(_folder, recursive: true);
    }

    private static async Task RequireAsync()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so there is no compose system.");
        if (Run(TimeSpan.FromMinutes(1), "image", "inspect", Mirage).Code != 0)
            Requirement.Missing($"The image {Mirage} of Mirage is not here. Pull it once, as docs/guides/paqvilo.md says.");
    }

    private string Container(string service) => $"{_project}-{service}-1";

    /// <summary>Logs every connection of the namespace of a service, see connections.pl.</summary>
    private async Task WatchAsync(string service, bool asWithoutInternet)
    {
        // Without a route an attempt to reach another network fails before a packet is sent. With one it is seen, and on an internal network goes nowhere.
        if (asWithoutInternet)
            await DockerAsync("run", "--rm", "--network", $"container:{Container(service)}", "--cap-add", "NET_ADMIN", "postgres:18-alpine", "ip", "route", "add", "default", "dev", "eth0");
        var sniffer = $"{_project}-watch-{service}";
        _sniffers.Add(sniffer);
        await DockerAsync("run", "-d", "--name", sniffer, "--user", "0", "--network", $"container:{Container(service)}", "--cap-add", "NET_RAW",
            "-v", $"{Repository.PathOf("tests", "Portaqor.IntegrationTests", "Deployment")}:/drive:ro", "--entrypoint", "perl", Mirage, "/drive/connections.pl");
        await Eventually.TrueAsync(async () => (await DockerAsync("logs", sniffer)).StartsWith("watching", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the log of connections");
    }

    private async Task<string> DriveAsync(string command, params string[] more)
    {
        string[] arguments =
        [
            "run", "--rm", "--name", $"{_project}-drive", "--network", $"container:{Container("net")}",
            "-v", $"{_project}_work:/workspace/demo:ro", "-v", $"{Repository.PathOf("samples", "environment")}:/sample:ro",
            "-v", $"{Repository.PathOf("tests", "Portaqor.IntegrationTests", "Deployment")}:/drive:ro",
            "-e", $"SAMPLE_PORTS={Ports}", "-e", "SAMPLE_ENVIRONMENT=/workspace/demo/environment.json",
            .. _files.Contains("compose.yml") ? (string[])["-v", $"{_project}_keys:/keys:ro", "-e", "NODE_EXTRA_CA_CERTS=/keys/ca/mirage.pem"] : [],
            .. more, "--entrypoint", "node", Mirage, "/drive/drive.mjs", command,
        ];
        var (code, output) = await Task.Run(() => Run(TimeSpan.FromMinutes(5), arguments), Token);
        if (code != 0) output += "\n" + await ComposeAsync(TimeSpan.FromMinutes(1), "logs", "--no-color", "--tail", "60");
        Assert.True(code == 0, $"drive.mjs {command} ended with {code}:\n{output}");
        return output;
    }

    /// <summary>Runs browser tests of <c>tests/browser</c> in a container that shares the network of the system, so the browser is inside too.</summary>
    private async Task BrowseAsync(params string[] specs)
    {
        var package = Repository.PathOf("src", "client", "node_modules", "@playwright", "test", "package.json");
        if (!File.Exists(package)) Requirement.Missing("Run 'npm ci' in src/client first. The browser tests use the Playwright that is locked there.");
        var version = JsonElement.Parse(await File.ReadAllTextAsync(package, Token)).GetProperty("version").GetString();
        string[] arguments =
        [
            "run", "--rm", "--name", $"{_project}-browser", "--network", $"container:{Container("net")}", "--init", "--ipc", "host", "--cpus", "2",
            "-v", $"{Repository.Root}:/repo:ro", "-v", $"{_project}_work:/workspace/demo:ro", "-v", $"{_project}_keys:/keys:ro", "-w", "/repo",
            "-e", "PORTAQOR_TESTS_LOCAL=1", "-e", $"SAMPLE_PORTS={Ports}", "-e", "SAMPLE_ENVIRONMENT=/workspace/demo/environment.json",
            "-e", "NODE_EXTRA_CA_CERTS=/keys/ca/mirage.pem",
            $"mcr.microsoft.com/playwright:v{version}-noble", "node", "src/client/node_modules/@playwright/test/cli.js", "test",
            "-c", "tests/browser/playwright.config.mjs", "--project=chromium", .. specs,
        ];
        var (code, output) = await Task.Run(() => Run(TimeSpan.FromMinutes(8), arguments), Token);
        TestContext.Current.TestOutputHelper?.WriteLine(output);
        Assert.True(code == 0, $"The browser tests inside the offline system ended with {code}:\n{output}");
        Assert.DoesNotContain("skipped", output, StringComparison.Ordinal);
        Assert.Matches(@"\b[1-9][0-9]* passed\b", output);
    }

    /// <summary>The ports that the compose files publish end with these digits.</summary>
    internal static string SelectPorts(string? configured, Func<int, bool> available)
    {
        // Mirage shares the network of host-a and host-b. The host machine cannot see their listeners.
        const int Reserved = 90;
        if (configured is { Length: > 0 })
        {
            if (int.TryParse(configured, CultureInfo.InvariantCulture, out var prefix) && prefix == Reserved)
                throw new ArgumentException("PORTAQOR_TESTS_PORTS=90 puts the portals on the hosts' ports 9001 and 9002.", nameof(configured));
            return configured;
        }

        int[] offsets = [0, 1, 2, 3, 5, 10, 11, 21, 30, 88];
        return Enumerable.Range(81, 19).First(prefix => prefix != Reserved && offsets.All(offset => available(prefix * 100 + offset)))
            .ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsFree(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task<string> KeyAsync(string name) => await ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "host-a", "cat", $"/keys/{name}.pem");

    private string[] Compose(string[] arguments) => ["compose", "-p", _project, .. _files.SelectMany(file => (string[])["-f", file]), .. arguments];

    private Task<string> ComposeAsync(TimeSpan limit, params string[] arguments) => SucceedAsync(limit, Compose(arguments));

    private static Task<string> DockerAsync(params string[] arguments) => SucceedAsync(TimeSpan.FromMinutes(2), arguments);

    private static async Task<string> SucceedAsync(TimeSpan limit, string[] arguments)
    {
        var (code, output) = await Task.Run(() => Run(limit, arguments), Token);
        Assert.True(code == 0, $"docker {string.Join(' ', arguments)} ended with {code}:\n{output}");
        return output.Trim();
    }

    /// <summary>Runs docker in the folder of the compose files, and returns what it wrote on both streams.</summary>
    private static (int Code, string Output) Run(TimeSpan limit, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Repository.PathOf("deploy") };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["SAMPLE_PORTS"] = Ports;
        start.Environment["PORTAQOR_SAMPLE_IMAGE"] = $"pq-{Name}-sample:compose";
        start.Environment["PORTAQOR_IMAGE"] = $"pq-{Name}-sample:compose";
        start.Environment["POSTGRES_PASSWORD"] = "invented-compose-password";
        start.Environment["PORTAQOR_SERVICE_PASSWORD"] = "invented-compose-service-password";
        foreach (var (variable, value) in Overrides) start.Environment[variable] = value;
        using var process = Process.Start(start)!;
        // Lines of both streams in the order in which they come; the streams are read at the same time, so neither blocks the program.
        var output = new List<string>();
        void Keep(object sender, DataReceivedEventArgs line)
        {
            if (line.Data is null) return;
            lock (output) output.Add(line.Data);
        }

        process.OutputDataReceived += Keep;
        process.ErrorDataReceived += Keep;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(limit))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            lock (output) return (-1, $"{string.Join('\n', output)}\nStopped after {limit}.");
        }

        process.WaitForExit();
        lock (output) return (process.ExitCode, string.Join('\n', output));
    }
}

/// <summary>One compose system at a time: each runs a Mirage and a PostgreSQL of its own, and they share one image.</summary>
[CollectionDefinition(Name)]
public sealed class ComposeGroup
{
    public const string Name = "compose";
}
