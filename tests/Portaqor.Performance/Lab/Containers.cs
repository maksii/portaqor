using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portaqor.Performance.Roles;
using Portaqor.TestKit;

namespace Portaqor.Performance.Lab;

/// <summary>
/// The system of one run in its own Docker network: PostgreSQL and every instance of the host limited to the cores and memory of the settings, the
/// fake Dataverse with its delay, and one load generator at a time. Everything it starts, and only that, is removed when it is disposed.
/// </summary>
/// <remarks>
/// In the network: <c>http://host-1:8080</c> and so on, <c>https://dataverse:8443</c>, <c>postgres</c>. From the runner the same are on random ports of
/// this machine. A scenario that needs failures uses <see cref="KillAsync"/>, <see cref="PauseAsync"/>, <see cref="ResumeAsync"/> and
/// <see cref="DataverseAsync"/>; containers are named by their alias, such as <c>host-1</c> or <c>postgres</c>.
/// </remarks>
internal sealed partial class Containers : IAsyncDisposable
{
    private const string Password = "perf";

    /// <summary>The control port of a stream generator, published on this machine.</summary>
    private static readonly string[] OwnPort = ["-p", "127.0.0.1::9000"];
    private readonly Settings _settings;
    private readonly string _prefix;
    private readonly List<string> _started = [];
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly CancellationToken _stop;
    private string _network = "";
    private string _volume = "";
    private string _image = "";
    private Uri _dataverse = new("http://127.0.0.1");
    private double? _fdatasync;

    private Containers(Settings settings, string name, string folder, CancellationToken stop)
    {
        _settings = settings;
        _prefix = $"pq-{name}-perf-";
        Folder = folder;
        _stop = stop;
    }

    /// <summary>Certificates, tokens and logs of this run.</summary>
    public string Folder { get; }

    /// <summary>The start of the names of all containers of the run.</summary>
    public string Prefix => _prefix;

    /// <summary>The instances, as a load generator in the network names them.</summary>
    public IReadOnlyList<string> Instances => [.. Enumerable.Range(1, _settings.Number("instances")).Select(i => AzureApps is null ? $"http://host-{i}:8080" : AzureHost(i).GetLeftPart(UriPartial.Authority))];

    /// <summary>The instances, from this machine.</summary>
    public List<Uri> Published { get; } = [];

    public Dictionary<string, string> Versions { get; } = new(StringComparer.Ordinal);

    public MachineLoad? Load { get; private set; }

    public Flush? Flush { get; private set; }

    public static async Task<Containers> StartAsync(Settings settings, string name, string run, string folder, CancellationToken cancellationToken)
    {
        var containers = new Containers(settings, name, folder, cancellationToken);
        try
        {
            await containers.StartAsync(name, run);
            return containers;
        }
        catch
        {
            await containers.DisposeAsync();
            throw;
        }
    }

    private async Task StartAsync(string name, string run)
    {
        if (AzureApps is not null)
        {
            await StartAzureAsync(run);
            return;
        }

        var certificates = Path.Combine(Folder, "certs");
        var load = Path.Combine(Folder, "load");
        Directory.CreateDirectory(Path.Combine(certificates, "ca"));
        Directory.CreateDirectory(load);
        Certificates(certificates, "dataverse");
        Tokens(certificates, load);
        await BuildAsync($"pq-{name}-perf:{run}");

        _network = $"{_prefix}{run}";
        await DockerAsync("network", "create", _network);
        _volume = $"{_prefix}{run}-pg";
        await DockerAsync("volume", "create", _volume);
        await StartPostgresAsync();
        await StartDataverseAsync(certificates);

        await DockerAsync(["run", "--rm", "--name", Track("upgrade"), "--network", _network, .. EnvironmentArguments(certificates, "postgres"), _image,
            "host", "upgrade", "--service-role", "portaqor_service"]);
        for (var i = 1; i <= _settings.Number("instances"); i++) await RunHostAsync(i);
        for (var i = 1; i <= _settings.Number("instances"); i++) await ReadyAsync(i);

        Versions["runtime"] = (await DockerAsync("exec", _prefix + "host-1", "dotnet", "--list-runtimes")).Split('\n')
            .First(line => line.StartsWith("Microsoft.AspNetCore.App", StringComparison.Ordinal)).Split(' ')[1];
    }

    private Task<string> RunHostAsync(int i) => DockerAsync(["run", "-d", "--name", Track($"host-{i}"), "--network", _network, "--network-alias", $"host-{i}", "-p", "127.0.0.1::8080",
        .. (_settings.All.GetValueOrDefault("clients") == "beside" ? OwnPort : []), .. Limits(), .. EnvironmentArguments(Path.Combine(Folder, "certs"), "portaqor_service", $"host-{i}"), _image, "host"]);

    private async Task ReadyAsync(int i)
    {
        var address = await PortAsync($"host-{i}", 8080);
        Published.Add(address);
        await WaitAsync($"host-{i}", new Uri(address, "/health/ready"));
    }

    private async Task StartPostgresAsync()
    {
        var image = _settings["postgres"];
        await DockerAsync(["run", "-d", "--name", Track("postgres"), "--network", _network, "--network-alias", "postgres", .. Limits(),
            "-e", $"POSTGRES_PASSWORD={Password}", "-e", "POSTGRES_DB=portaqor", "-v", $"{_volume}:/var/lib/postgresql", image,
            "postgres", "-c", "fsync=on", "-c", "max_connections=200", "-c", "track_wal_io_timing=on",
            .. _settings.Prefixed("pg.").SelectMany(entry => new[] { "-c", $"{entry.Key}={entry.Value}" })]);
        await WaitAsync("postgres", async () => await DockerAsync("exec", _prefix + "postgres", "pg_isready", "-h", "127.0.0.1", "-U", "postgres", "-d", "portaqor") != "");
        await SqlAsync($"CREATE ROLE portaqor_service LOGIN PASSWORD '{Password}'");
        Versions["postgres"] = (await SqlAsync("SHOW server_version")).Split(' ')[0];

        // The flush of one 8 kB write on the volume, before any load. fdatasync is what PostgreSQL uses on Linux.
        var text = await DockerAsync("exec", _prefix + "postgres", "pg_test_fsync", "-s", "1", "-f", "/var/lib/postgresql/flush-test");
        var line = text.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("fdatasync", StringComparison.Ordinal));
        if (line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [.., var micros, "usecs/op"])
            _fdatasync = Math.Round(double.Parse(micros, CultureInfo.InvariantCulture) / 1000, 3);
        Flush = new Flush(_fdatasync, null, 0);
    }

    private async Task StartDataverseAsync(string certificates)
    {
        await DockerAsync(["run", "-d", "--name", Track("dataverse"), "--network", _network, "--network-alias", "dataverse", "-p", "127.0.0.1::9000",
            "-v", $"{certificates}:/certs:ro", "-e", $"PERF_DELAY_MS={_settings["delay"]}", "-e", $"PERF_DOP={_settings["dop"]}",
            "-e", $"PERF_CONTACTS={_settings["contacts"]}", "-e", $"PERF_ITEMS={_settings["items"]}", "-e", $"PERF_PAYLOAD={_settings["payload"]}",
            "-e", $"PERF_SITES={_settings["sites"]}", .. _settings.Prefixed("dv.").SelectMany(entry => new[] { "-e", $"{entry.Key}={entry.Value}" }),
            _image, "dataverse"]);
        _dataverse = await PortAsync("dataverse", 9000);
        await WaitAsync("dataverse", new Uri(_dataverse, "/ready"));
    }

    private List<string> Limits() => ["--cpus", _settings["cpus"], "--memory", _settings["memory"], "--memory-swap", _settings["memory"]];

    /// <param name="certificates">Folder of the certificates.</param>
    /// <param name="databaseUser">Who connects.</param>
    /// <param name="alias">The instance, for settings such as <c>env.host-2:NAME</c> that are for one only. Null: the upgrade.</param>
    private List<string> EnvironmentArguments(string certificates, string databaseUser, string? alias = null)
    {
        var settings = HostSettings(alias, databaseUser);
        List<string> arguments = ["-v", $"{certificates}:/certs:ro", "--log-opt", "max-size=20m"];
        foreach (var (key, value) in settings) arguments.AddRange(["-e", $"{key}={value}"]);
        return arguments;
    }

    private Dictionary<string, string> HostSettings(string? alias, string databaseUser = "portaqor_service")
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ASPNETCORE_HTTP_PORTS"] = "8080",
            ["ConnectionStrings__Portaqor"] = $"Host=postgres;Database=portaqor;Username={databaseUser};Password={Password};Maximum Pool Size=40",
            ["Portaqor__Environments__main__Url"] = "https://dataverse:8443",
            ["Portaqor__Environments__main__Primary"] = "true",
            [$"Portaqor__Sites__{World.Site}__Environment"] = "main",
            [$"Portaqor__Sites__{World.Site}__WebsiteId"] = World.WebsiteId.ToString("D"),
            [$"Portaqor__Sites__{World.Site}__PermissionModel"] = "Standard",
            [$"Portaqor__Sites__{World.Site}__Issuer"] = World.Issuer,
            [$"Portaqor__Sites__{World.Site}__Origin"] = World.Origin,
            [$"Portaqor__Sites__{World.Site}__ClientId"] = World.ClientId,
            [$"Portaqor__Sites__{World.Site}__PublicKeys__0"] = "/certs/portal.pem",
            ["Portaqor__Proxy__None"] = "true",
            ["Portaqor__Services__slow__Url"] = AzureApps is null ? "http://slow:8080/" : $"{AzureRole("slow")}/",
            ["Portaqor__Services__slow__AllowedNetworks__0"] = "10.0.0.0/8",
            ["Portaqor__Services__slow__AllowedNetworks__1"] = "172.16.0.0/12",
            ["Portaqor__Services__slow__AllowedNetworks__2"] = "192.168.0.0/16",
            // Addresses of the apps of Azure Container Apps.
            ["Portaqor__Services__slow__AllowedNetworks__3"] = "100.64.0.0/10",
            // Longer than the service takes to answer, so no call is repeated.
            ["Portaqor__Services__slow__Timeout"] = "00:00:45",
            ["Logging__LogLevel__Default"] = "Information",
            ["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning",
            // The certificate authority of the fake Dataverse, beside the system's.
            ["SSL_CERT_DIR"] = "/certs/ca:/etc/ssl/certs",
            ["Perf__SlowMs"] = _settings.Slow ?? "0",
        };
        if (_settings.Number("sites") > 1)
        {
            var partner = $"Portaqor__Sites__{World.PartnerSite}__";
            settings[partner + "Environment"] = "main";
            settings[partner + "WebsiteId"] = World.PartnerWebsiteId.ToString("D");
            settings[partner + "PermissionModel"] = "Standard";
            settings[partner + "Issuer"] = World.PartnerIssuer;
            settings[partner + "Origin"] = World.PartnerOrigin;
            settings[partner + "ClientId"] = World.ClientId;
            settings[partner + "PublicKeys__0"] = "/certs/partner.pem";
        }

        foreach (var (key, value) in _settings.Instance)
        {
            if (key.Split(':', 2) is [var only, var name])
            {
                if (only == alias) settings[name] = value;
            }
            else
            {
                settings[key] = value;
            }
        }
        return settings;
    }

    private static void Certificates(string folder, string dataverse)
    {
        var now = DateTimeOffset.UtcNow;
        using var authorityKey = RSA.Create(2048);
        var authorityRequest = new CertificateRequest("CN=Portaqor performance lab", authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var authority = authorityRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));

        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest($"CN={dataverse}", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dataverse);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var server = request.Create(authority, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(8));

        File.WriteAllText(Path.Combine(folder, "ca", "ca.pem"), authority.ExportCertificatePem());
        File.WriteAllText(Path.Combine(folder, "server.pem"), server.ExportCertificatePem());
        File.WriteAllText(Path.Combine(folder, "server.key"), serverKey.ExportPkcs8PrivateKeyPem());
    }

    private void Tokens(string certificates, string load)
    {
        List<(string Issuer, string Key, string Tokens)> portals = [(World.Issuer, "portal.pem", "contacts.json")];
        if (_settings.Number("sites") > 1) portals.Add((World.PartnerIssuer, "partner.pem", "partners.json"));
        foreach (var (issuer, key, tokens) in portals)
        {
            // Longer than any run. The key exists only for this run.
            var portal = new FakePortal(World.ClientId, issuer) { TokenLifetime = TimeSpan.FromHours(3) };
            File.WriteAllText(Path.Combine(certificates, key), portal.Key.CertificatePem());
            var contacts = Enumerable.Range(0, _settings.Number("contacts")).Select(i => new Contact(
                portal.Token(World.Contact(i)), [.. Enumerable.Range(0, _settings.Number("items")).Select(j => World.Item(i, j))]));
            File.WriteAllText(Path.Combine(load, tokens), JsonSerializer.Serialize(contacts, JsonSerializerOptions.Web));
            portal.Key.Dispose();
        }
    }

    /// <summary>The image holds the build output of the runner itself, so it runs exactly what was just built.</summary>
    private async Task BuildAsync(string tag)
    {
        var context = Path.Combine(Folder, "image");
        var app = Directory.CreateDirectory(Path.Combine(context, "app")).FullName;
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(app, Path.GetRelativePath(AppContext.BaseDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        File.Copy(Path.Combine(AppContext.BaseDirectory, "Dockerfile"), Path.Combine(context, "Dockerfile"), overwrite: true);
        await DockerAsync("build", "--quiet", "-t", tag, context);
        _image = tag;
        Directory.Delete(context, recursive: true);
    }

    // ------------------------------------------------------------------------------------------------ for scenarios

    /// <summary>One more instance, while the run goes on. Returns its address inside the network.</summary>
    public async Task<string> AddInstanceAsync()
    {
        var next = Published.Count + 1;
        if (AzureApps is not null) return await AzureAddInstanceAsync(next);
        await RunHostAsync(next);
        await ReadyAsync(next);
        return $"http://host-{next}:8080";
    }

    /// <summary>Starts a role of the lab's own image that stays, such as an outside service, under its alias in the network. Returns its address.</summary>
    public async Task<string> StartRoleAsync(string role)
    {
        if (AzureApps is not null) return await AzureStartRoleAsync(role);
        await DockerAsync(["run", "-d", "--name", Track(role), "--network", _network, "--network-alias", role, .. Limits(), _image, role]);
        return $"http://{role}:8080";
    }

    /// <summary>The address of the fake Dataverse, as the instances and the load generators reach it.</summary>
    public static string DataverseAddress => AzureApps is null ? "https://dataverse:8443" : $"https://{AppName("dataverse")}:8443";

    /// <summary>Runs k6 with a script of the folder <c>load</c>, and returns the metrics of its summary.</summary>
    public async Task<JsonNode> K6Async(string script, IReadOnlyDictionary<string, string> environment, TimeSpan limit)
    {
        if (AzureApps is not null) return await AzureK6Async(script, environment, limit);
        var scripts = Path.Combine(AppContext.BaseDirectory, "load");
        List<string> arguments = ["run", "--rm", "--name", Track("k6"), "--network", _network,
            "-v", $"{Path.Combine(Folder, "load")}:/load:ro", "-v", $"{scripts}:/scripts:ro"];
        foreach (var (key, value) in environment) arguments.AddRange(["-e", $"{key}={value}"]);
        arguments.AddRange(["grafana/k6", "run", "--quiet", $"/scripts/{script}"]);
        var output = await Command.RunAsync("docker", arguments, _stop, limit);
        return JsonNode.Parse(output[output.IndexOf('{', StringComparison.Ordinal)..])!;
    }

    /// <summary>Runs a role of the lab's own image as load generator, and returns the JSON of its last line.</summary>
    /// <param name="role">The first argument of the program.</param>
    /// <param name="options">The other arguments.</param>
    /// <param name="limit">How long it may run.</param>
    /// <param name="limited">With the cores and memory of an instance, to compare it with one.</param>
    public async Task<JsonNode> GenerateAsync(string role, IEnumerable<string> options, TimeSpan limit, bool limited = false)
    {
        if (AzureApps is not null) return await AzureGenerateAsync(role, options, limit, limited);
        var output = await Command.RunAsync("docker",
            ["run", "--rm", "--name", Track(role), "--network", _network, "-v", $"{Path.Combine(Folder, "load")}:/load:ro",
                "-v", $"{Path.Combine(Folder, "certs")}:/certs:ro", "-e", "SSL_CERT_DIR=/certs/ca:/etc/ssl/certs",
                .. limited ? Limits() : [], _image, role, .. options],
            _stop, limit);
        return JsonNode.Parse(output.TrimEnd().Split('\n')[^1])!;
    }

    /// <summary>
    /// Starts a role of the lab's own image that runs until the end and takes its orders on port 9000, such as the load generator for streams.
    /// Returns that address.
    /// </summary>
    public async Task<Uri> StartGeneratorAsync(string role, IEnumerable<string> options)
    {
        if (AzureApps is not null) return await AzureGeneratorAsync(role, options);
        await DockerAsync(["run", "-d", "--name", Track(role), "--network", _network, "-p", "127.0.0.1::9000", "-v", $"{Path.Combine(Folder, "load")}:/load:ro",
            _image, role, .. options]);
        var address = await PortAsync(role, 9000);
        await WaitAsync(role, new Uri(address, "/status"));
        return address;
    }

    /// <summary>
    /// The load generators for live streams, and their control addresses. <c>1</c>: one, beside the runner. A number: so many, each in a
    /// container of its own. <c>beside</c>: one for each instance in the network of that instance, which reaches it over localhost.
    /// </summary>
    public async Task<IReadOnlyList<Uri>> StartStreamGeneratorsAsync(string clients, IReadOnlyList<string> follow)
    {
        if (clients == "1")
        {
            return [await StartGeneratorAsync("streams",
                [$"bases={string.Join(',', Instances)}", "contacts=/load/contacts.json", $"follow={string.Join(',', follow)}"])];
        }

        if (AzureApps is not null) return await AzureStreamGeneratorsAsync(clients, follow);
        var beside = clients == "beside";
        var addresses = new List<Uri>();
        for (var i = 1; i <= (beside ? Instances.Count : int.Parse(clients, CultureInfo.InvariantCulture)); i++)
        {
            var name = $"streams-{i}";
            await DockerAsync(["run", "-d", "--name", Track(name), "--network", beside ? $"container:{_prefix}host-{i}" : _network,
                .. (beside ? Array.Empty<string>() : OwnPort), _image, "streams",
                $"bases={(beside ? "http://localhost:8080" : string.Join(',', Instances))}", $"follow={string.Join(',', follow)}"]);
            var address = await PortAsync(beside ? $"host-{i}" : name, 9000);
            await WaitAsync(name, new Uri(address, "/status"));
            addresses.Add(address);
        }

        return addresses;
    }

    /// <summary>A question to the instance with this number. The port is asked for each time, because a started instance has a new one.</summary>
    public async Task<JsonNode> HostGetAsync(int instance, string path) =>
        JsonNode.Parse(await _http.GetStringAsync(new Uri(AzureApps is null ? await PortAsync($"host-{instance}", 8080) : AzureHost(instance), path), _stop))!;

    /// <summary>The control address of the fake Dataverse, such as <c>stats</c> with GET or <c>fault?kind=throttled</c> with POST.</summary>
    public async Task<JsonNode?> DataverseAsync(HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, new Uri(_dataverse, path));
        using var response = await _http.SendAsync(request, _stop);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(_stop);
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    /// <summary>One statement in the database of the run, as the owner. Returns the values separated by <c>|</c>.</summary>
    public async Task<string> SqlAsync(string sql) => AzureApps is not null ? await AzureSqlAsync(sql) :
        (await DockerAsync("exec", _prefix + "postgres", "psql", "-U", "postgres", "-d", "portaqor", "-v", "ON_ERROR_STOP=1", "-tAc", sql)).Trim();

    /// <summary>Ends a container without warning. <see cref="ResumeAsync"/> starts it again.</summary>
    public Task KillAsync(string alias) => AzureApps is not null ? AzureKillAsync(alias) : DockerAsync("kill", _prefix + alias);

    /// <summary>Whether the process of a container still runs. On Azure the platform starts it again, so it counts as running.</summary>
    public async Task<bool> IsRunningAsync(string alias)
    {
        if (AzureApps is not null) return await AzureIsRunningAsync(alias);
        var state = (await DockerAsync("inspect", "--format", "{{.State.Running}} oomKilled={{.State.OOMKilled}} exit={{.State.ExitCode}}", _prefix + alias)).Trim();
        Console.WriteLine($"   {alias} running={state}");
        return state.StartsWith("true", StringComparison.Ordinal);
    }

    /// <summary>Freezes a container. <see cref="ResumeAsync"/> thaws it.</summary>
    public Task PauseAsync(string alias) => DockerAsync("pause", _prefix + alias);

    /// <summary>Thaws a paused container, or starts a killed one. A started instance has a new published port.</summary>
    public async Task ResumeAsync(string alias)
    {
        // Azure has started a killed instance again by itself.
        if (AzureApps is not null) return;

        var state = (await DockerAsync("inspect", "--format", "{{.State.Status}}", _prefix + alias)).Trim();
        await DockerAsync(state == "paused" ? "unpause" : "start", _prefix + alias);
    }

    /// <summary>
    /// Runs the load of a measurement: the counters of Dataverse start at zero, the machine is watched, and the flushes of PostgreSQL are counted.
    /// It adds the values that every scenario has: Dataverse requests, and cores and memory of the instances and PostgreSQL.
    /// </summary>
    /// <returns>The same Dataverse counters for scenarios that need the breakdown.</returns>
    public async Task<JsonNode> MeasureAsync(Report report, Func<Task> load, string prefix = "")
    {
        const string Wal = "SELECT coalesce(sum(fsyncs), 0), coalesce(sum(fsync_time), 0) FROM pg_stat_io WHERE object = 'wal'";
        await DataverseAsync(HttpMethod.Post, "reset");
        var before = (await SqlAsync(Wal)).Split('|').Select(text => double.Parse(text, CultureInfo.InvariantCulture)).ToArray();
        MachineLoad machine;
        if (AzureApps is null)
        {
            await using var sampler = new Machines.Sampler(_prefix);
            await load();
            machine = await sampler.StopAsync();
        }
        else
        {
            // There is no machine to watch: processor use comes from the metrics of Azure, for the times of this line (azure/collect.sh).
            var from = DateTime.UtcNow;
            using var done = new CancellationTokenSource();
            var sampling = Sampler.On ? SampleDatabaseAsync(done.Token) : Task.CompletedTask;
            await load();
            await done.CancelAsync();
            await sampling;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"WINDOW {Path.GetFileName(Folder)[16..]} {from:yyyy-MM-ddTHH:mm:ssZ} {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}"));
            machine = new MachineLoad(0, 0, 0, false, 0, new Dictionary<string, ContainerUse>());
        }

        var stats = (await DataverseAsync(HttpMethod.Get, "stats"))!;
        var after = (await SqlAsync(Wal)).Split('|').Select(text => double.Parse(text, CultureInfo.InvariantCulture)).ToArray();
        var syncs = after[0] - before[0];
        Flush = new Flush(_fdatasync, syncs > 0 ? Math.Round((after[1] - before[1]) / syncs, 3) : null, (long)syncs);
        // With several measurements in one scenario, the worst disturbance counts.
        Load = Load is null || machine.OutsideCoresMean > Load.OutsideCoresMean
            ? machine with { Disturbed = machine.Disturbed || (Load?.Disturbed ?? false) }
            : Load with { Disturbed = Load.Disturbed || machine.Disturbed };

        // Counted over the whole load, so two runs with the same settings compare.
        report.Add(new Metric($"{prefix}dataverse.requests", stats["requests"]!.GetValue<double>(), "requests", Better.Lower, Slack: 20));
        var hosts = machine.Containers.Where(entry => entry.Key.StartsWith("host-", StringComparison.Ordinal)).Select(entry => entry.Value).ToList();
        if (hosts.Count > 0)
        {
            report.Add(new Metric($"{prefix}host.cpu", Math.Round(hosts.Sum(use => use.CpuMean), 2), "cores", Better.Lower, Slack: 0.2));
            report.Add(new Metric($"{prefix}host.memory.max", hosts.Max(use => use.MemoryMaxMb), "MB", Better.Lower, Slack: 100));
        }

        if (machine.Containers.TryGetValue("postgres", out var postgres)) report.Add(new Metric($"{prefix}postgres.cpu", postgres.CpuMean, "cores", Better.Lower, Slack: 0.2));
        return stats;
    }

    // ------------------------------------------------------------------------------------------------ docker

    private string Track(string alias)
    {
        var name = _prefix + alias;
        if (!_started.Contains(name)) _started.Add(name);
        return name;
    }

    private Task<string> DockerAsync(params string[] arguments) => Command.DockerAsync(_stop, arguments);

    private async Task<Uri> PortAsync(string alias, int port)
    {
        var text = await DockerAsync("port", _prefix + alias, $"{port}/tcp");
        return new Uri($"http://{text.Split('\n')[0].Trim()}");
    }

    private Task WaitAsync(string alias, Uri address) => WaitAsync(alias, async () =>
    {
        using var response = await _http.GetAsync(address, _stop);
        return response.IsSuccessStatusCode;
    });

    private async Task WaitAsync(string alias, Func<Task<bool>> ready)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            try
            {
                if (await ready()) return;
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or SocketException or IOException)
            {
                // Not yet.
            }

            var state = (await DockerAsync("inspect", "--format", "{{.State.Status}}", _prefix + alias)).Trim();
            if (state != "running" || DateTime.UtcNow > deadline)
                throw new InvalidOperationException($"{alias} did not become ready ({state}). Its log is in {Folder}.");
            await Task.Delay(200, _stop);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Also after Ctrl+C: the clean-up has a time limit of its own.
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        // Newest first: the instances go before the database, so their logs do not end with a lost connection.
        foreach (var name in Enumerable.Reverse(_started))
        {
            try
            {
                if (name.EndsWith("-k6", StringComparison.Ordinal) || name.EndsWith("-upgrade", StringComparison.Ordinal)
                    || name.EndsWith("-loader", StringComparison.Ordinal))
                {
                    await Command.DockerAsync(limit.Token, "rm", "-f", name);
                    continue;
                }

                var log = await Command.RunAsync("docker", ["logs", "--tail", "2000", name], limit.Token);
                await File.WriteAllTextAsync(Path.Combine(Folder, $"{name[_prefix.Length..]}.log"), log, limit.Token);
                await Command.DockerAsync(limit.Token, "rm", "-f", "-v", name);
            }
            catch (InvalidOperationException)
            {
                // It was never started, or it removed itself.
            }
        }

        _started.Clear();
        StopProcesses();
        foreach (var (kind, what) in new[] { ("volume", _volume), ("network", _network), ("image", _image) })
        {
            if (what.Length == 0) continue;
            try
            {
                await Command.DockerAsync(limit.Token, kind, "rm", what);
            }
            catch (InvalidOperationException exception)
            {
                await Console.Error.WriteLineAsync($"Could not remove the {kind} {what}: {exception.Message}");
            }
        }

        _http.Dispose();
        // Tokens and keys of the run.
        foreach (var folder in new[] { "certs", "load" })
            if (Directory.Exists(Path.Combine(Folder, folder))) Directory.Delete(Path.Combine(Folder, folder), recursive: true);
    }
}
