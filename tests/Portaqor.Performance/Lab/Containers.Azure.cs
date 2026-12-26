using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;

namespace Portaqor.Performance.Lab;

/// <summary>
/// The same lab on Azure Container Apps, see <c>azure/README.md</c>. The runner is a job in the environment of the instances: it sets up the
/// apps of the instances and of the fake Dataverse through Azure Resource Manager, makes the database again on a flexible server for each scenario,
/// and runs k6 and the stream client as processes of its own. Nothing here runs when <c>PERF_AZURE_APPS</c> is not set.
/// </summary>
internal sealed partial class Containers
{
    /// <summary>The start of the resource ID of the apps, up to and including the prefix of their names. Null: the lab runs in Docker.</summary>
    internal static string? AzureApps => System.Environment.GetEnvironmentVariable("PERF_AZURE_APPS");

    private const int ControlPort = 9000;

    /// <summary>The apps for instances that <c>azure/lab.bicep</c> makes.</summary>
    private const int Apps = 3;
    private readonly List<Process> _processes = [];

    private static string Required(string name) => System.Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set.");

    private static string AppName(string alias) => AzureApps![(AzureApps!.LastIndexOf('/') + 1)..] + (alias == "dataverse" ? "dv" : alias);

    /// <summary>Internal TCP ingress: one port for each app, so that no two apps of the environment share one.</summary>
    private static int HostPort(int instance) => 8180 + instance;

    private static Uri AzureHost(int instance) => new($"http://{AppName($"host-{instance}")}:{HostPort(instance)}");

    private static string Database(string user, string database = "portaqor") =>
        $"Host={Required("PERF_DATABASE_HOST")};Database={database};Username={(user == "postgres" ? "perfadmin" : user)};Password={Required("PERF_DATABASE_PASSWORD")};SSL Mode=Require";

    private string _run = "";

    private async Task StartAzureAsync(string run)
    {
        _run = run;
        var certificates = Path.Combine(Folder, "certs");
        var load = Path.Combine(Folder, "load");
        Directory.CreateDirectory(Path.Combine(certificates, "ca"));
        Directory.CreateDirectory(load);
        Certificates(certificates, AppName("dataverse"));
        Tokens(certificates, load);
        // Where the scripts of k6 and the stream client read the contacts, as in Docker.
        foreach (var file in Directory.EnumerateFiles(load)) File.Copy(file, Path.Combine("/load", Path.GetFileName(file)), overwrite: true);

        // Instances of an earlier run must be gone before the new database is there, or they claim its jobs. The platform stops the old revision of an
        // app only some time after the new one is ready.
        for (var i = 1; i <= Apps; i++)
            await SetAppAsync($"host-{i}", ["slow"], [], run, certificates, []);
        await Task.Delay(TimeSpan.FromSeconds(60), _stop);
        await ExecuteAsync(Database("postgres", "postgres"),
            "DROP DATABASE IF EXISTS portaqor WITH (FORCE)", "CREATE DATABASE portaqor",
            "DO $$ BEGIN CREATE ROLE portaqor_service; EXCEPTION WHEN duplicate_object THEN NULL; END $$",
            $"ALTER ROLE portaqor_service LOGIN PASSWORD '{Required("PERF_DATABASE_PASSWORD")}'");
        Versions["postgres"] = (await SqlAsync("SHOW server_version")).Split(' ')[0];
        Versions["runtime"] = Environment.Version.ToString();
        Flush = new Flush(null, null, 0);

        var dataverse = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PERF_URL"] = $"https://{AppName("dataverse")}:8443", ["PERF_DELAY_MS"] = _settings["delay"], ["PERF_DOP"] = _settings["dop"],
            ["PERF_CONTACTS"] = _settings["contacts"], ["PERF_ITEMS"] = _settings["items"], ["PERF_PAYLOAD"] = _settings["payload"],
            ["PERF_SITES"] = _settings["sites"],
        };
        foreach (var (key, value) in _settings.Prefixed("dv.")) dataverse[key] = value;
        await SetAppAsync("dataverse", ["dataverse"], dataverse, run, certificates, ["server.pem", "server.key"]);
        _dataverse = new Uri($"http://{AppName("dataverse")}:{ControlPort}");
        await WaitReadyAsync(new Uri(_dataverse, "/ready"));

        var upgrade = new ProcessStartInfo("dotnet", [typeof(Containers).Assembly.Location, "host", "upgrade", "--service-role", "portaqor_service"]);
        foreach (var (key, value) in AzureSettings("postgres", null, certificates)) upgrade.Environment[key] = value;
        using (var process = Process.Start(upgrade)!)
        {
            await process.WaitForExitAsync(_stop);
            if (process.ExitCode != 0) throw new InvalidOperationException($"upgrade ended with {process.ExitCode}.");
        }

        for (var i = 1; i <= _settings.Number("instances"); i++)
            await SetAppAsync($"host-{i}", ["host"], AzureSettings("portaqor_service", $"host-{i}", "/certs"), run, certificates, ["portal.pem", "partner.pem"]);
        for (var i = 1; i <= _settings.Number("instances"); i++)
        {
            await WaitReadyAsync(new Uri(AzureHost(i), "/health/ready"));
            Published.Add(AzureHost(i));
        }
    }

    /// <summary>The settings of an instance in Docker, with the addresses of Azure.</summary>
    private Dictionary<string, string> AzureSettings(string databaseUser, string? alias, string certificates)
    {
        var settings = HostSettings(alias);
        settings["Perf__Killable"] = "true";
        settings["ConnectionStrings__Portaqor"] = Database(databaseUser) + ";Maximum Pool Size=40";
        settings["Portaqor__Environments__main__Url"] = $"https://{AppName("dataverse")}:8443";
        settings["Portaqor__Sites__customers__PublicKeys__0"] = $"{(alias is null ? certificates : "/certs")}/portal.pem";
        if (_settings.Number("sites") > 1) settings["Portaqor__Sites__partners__PublicKeys__0"] = $"{(alias is null ? certificates : "/certs")}/partner.pem";
        // The settings of the outside service stay, because the host registers it; nothing of this run calls it.
        settings["SSL_CERT_DIR"] = (alias is null ? Path.Combine(certificates, "ca") : "/ca") + ":/etc/ssl/certs";
        return settings;
    }

    /// <summary>An outside service and a bare web server run in the app of an instance that the scenario does not use: they have its size.</summary>
    private static string AzureRoleApp(string role) => role switch
    {
        "slow" => "host-3",
        "bare" => "host-2",
        _ => throw new NotSupportedException($"On Azure the lab has no app for the role {role}."),
    };

    private static string AzureRole(string role) => AzureHost(AzureRoleApp(role)[^1] - '0').GetLeftPart(UriPartial.Authority);

    private async Task<string> AzureStartRoleAsync(string role)
    {
        if (_settings.Number("instances") > 1) throw new NotSupportedException($"On Azure the role {role} takes the app of an instance.");
        await SetAppAsync(AzureRoleApp(role), [role], [], _run, Path.Combine(Folder, "certs"), []);
        // The ingress needs some seconds to send to a new revision.
        await Task.Delay(TimeSpan.FromSeconds(15), _stop);
        return AzureRole(role);
    }

    private async Task<string> AzureAddInstanceAsync(int instance)
    {
        var certificates = Path.Combine(Folder, "certs");
        await SetAppAsync($"host-{instance}", ["host"], AzureSettings("portaqor_service", $"host-{instance}", "/certs"), _run, certificates, ["portal.pem", "partner.pem"]);
        await WaitReadyAsync(new Uri(AzureHost(instance), "/health/ready"));
        Published.Add(AzureHost(instance));
        return AzureHost(instance).GetLeftPart(UriPartial.Authority);
    }

    /// <summary>A generator as a process of the runner. A limited one gets the processor count of an instance, not its memory limit.</summary>
    private async Task<JsonNode> AzureGenerateAsync(string role, IEnumerable<string> options, TimeSpan limit, bool limited)
    {
        var start = Own("dotnet", [typeof(Containers).Assembly.Location, role, .. options]);
        if (limited) start.Environment["DOTNET_PROCESSOR_COUNT"] = _settings["cpus"];
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        deadline.CancelAfter(limit);
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0) throw new InvalidOperationException($"{role} ended with {process.ExitCode}.");
        return JsonNode.Parse((await output).TrimEnd().Split('\n')[^1])!;
    }

    /// <summary>True when no container of the app has been started again.</summary>
    private async Task<bool> AzureIsRunningAsync(string alias)
    {
        var app = alias == "bare" ? AzureRoleApp(alias) : alias;
        var revision = (string)(await ManageAsync(HttpMethod.Get, app, "", null))!["properties"]!["latestRevisionName"]!;
        var replicas = (await ManageAsync(HttpMethod.Get, app, $"/revisions/{revision}/replicas", null))!["value"]!.AsArray();
        var restarts = replicas.Sum(replica => replica!["properties"]!["containers"]!.AsArray().Sum(container => (int?)container!["restartCount"] ?? 0));
        Console.WriteLine($"   {alias} replicas={replicas.Count} restarts={restarts}");
        return replicas.Count > 0 && restarts == 0;
    }

    /// <summary>A new revision of an app with this role of the lab, its settings and its certificates, and waits until it is the one that runs.</summary>
    private async Task SetAppAsync(
        string alias, string[] command, Dictionary<string, string> environment, string run, string certificates, string[] files, string[]? beside = null)
    {
        var secrets = new JsonArray();
        JsonArray Volume(IEnumerable<(string Name, string Path)> entries)
        {
            var list = new JsonArray();
            foreach (var (name, path) in entries)
            {
                if (!File.Exists(path)) continue;
                var secret = name.Replace('.', '-');
                secrets.Add(new JsonObject { ["name"] = secret, ["value"] = File.ReadAllText(path) });
                list.Add(new JsonObject { ["secretRef"] = secret, ["path"] = name });
            }

            return list;
        }

        var volumes = new JsonArray(
            new JsonObject { ["name"] = "certs", ["storageType"] = "Secret", ["secrets"] = Volume(files.Select(f => (f, Path.Combine(certificates, f)))) },
            new JsonObject { ["name"] = "ca", ["storageType"] = "Secret", ["secrets"] = Volume([("ca.pem", Path.Combine(certificates, "ca", "ca.pem"))]) });
        if (Sampler.On) environment = new Dictionary<string, string>(environment) { ["PERF_SAMPLE"] = "1" };
        var env = new JsonArray([.. environment.Append(new("PERF_RUN", run)).Select(e => (JsonNode)new JsonObject { ["name"] = e.Key, ["value"] = e.Value })]);
        JsonObject Container(string name, string[] arguments, JsonArray variables) => new()
        {
            ["name"] = name, ["image"] = Required("PERF_IMAGE"), ["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]), ["env"] = variables,
            ["resources"] = new JsonObject { ["cpu"] = Cores, ["memory"] = string.Create(CultureInfo.InvariantCulture, $"{2 * Cores}Gi") },
            ["volumeMounts"] = new JsonArray(
                new JsonObject { ["volumeName"] = "certs", ["mountPath"] = "/certs" }, new JsonObject { ["volumeName"] = "ca", ["mountPath"] = "/ca" }),
        };
        var containers = new JsonArray(Container("lab", command, env));
        if (beside is not null)
            containers.Add((JsonNode)Container("beside", beside, Sampler.On ? new JsonArray(new JsonObject { ["name"] = "PERF_SAMPLE", ["value"] = "1" }) : []));
        var body = new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["configuration"] = new JsonObject { ["secrets"] = secrets },
                ["template"] = new JsonObject
                {
                    ["containers"] = containers,
                    ["volumes"] = volumes,
                    ["scale"] = new JsonObject { ["minReplicas"] = 1, ["maxReplicas"] = 1 },
                },
            },
        };
        await ManageAsync(HttpMethod.Patch, alias, "", body);

        // The revision that was asked for runs, and is the only one.
        await Task.Delay(TimeSpan.FromSeconds(10), _stop);
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (true)
        {
            var app = (await ManageAsync(HttpMethod.Get, alias, "", null))!["properties"]!;
            var latest = (string?)app["latestRevisionName"];
            if ((string?)app["provisioningState"] == "Succeeded" && latest == (string?)app["latestReadyRevisionName"]) return;
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException($"{alias} did not get ready: {app["provisioningState"]}, {latest}.");
            await Task.Delay(TimeSpan.FromSeconds(5), _stop);
        }
    }

    /// <summary>The cores of an app. The Consumption profile gives 2 GB with each core, so the memory of the settings cannot be chosen.</summary>
    private double Cores => double.Parse(_settings["cpus"], CultureInfo.InvariantCulture);

    /// <summary>A request to Azure Resource Manager for one app, as the managed identity of the runner.</summary>
    private async Task<JsonNode?> ManageAsync(HttpMethod method, string alias, string action, JsonNode? body)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get,
            $"{Required("IDENTITY_ENDPOINT")}?resource=https://management.azure.com/&api-version=2019-08-01&client_id={Required("AZURE_CLIENT_ID")}");
        ask.Headers.Add("X-IDENTITY-HEADER", Required("IDENTITY_HEADER"));
        using var answer = await _http.SendAsync(ask, _stop);
        answer.EnsureSuccessStatusCode();
        var token = (string)JsonNode.Parse(await answer.Content.ReadAsStringAsync(_stop))!["access_token"]!;

        var app = AzureApps![..(AzureApps!.LastIndexOf('/') + 1)] + AppName(alias);
        using var request = new HttpRequestMessage(method, $"https://management.azure.com{app}{action}?api-version=2025-01-01");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, _stop);
        var text = await response.Content.ReadAsStringAsync(_stop);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {alias}{action}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    private async Task WaitReadyAsync(Uri address)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            try
            {
                using var response = await _http.GetAsync(address, _stop);
                if (response.IsSuccessStatusCode) return;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !_stop.IsCancellationRequested)
            {
                // Not yet.
            }

            if (DateTime.UtcNow > deadline) throw new InvalidOperationException($"{address} did not become ready.");
            await Task.Delay(500, _stop);
        }
    }

    private static async Task ExecuteAsync(string connectionString, params string[] statements)
    {
        await using var source = NpgsqlDataSource.Create(connectionString + ";Pooling=false");
        foreach (var statement in statements)
        {
            await using var command = source.CreateCommand(statement);
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>As <c>psql -tA</c> writes it: every value as text, joined with <c>|</c>, one line for each row.</summary>
    private async Task<string> AzureSqlAsync(string sql)
    {
        await using var source = NpgsqlDataSource.Create(Database("postgres") + ";Pooling=false;Command Timeout=300");
        await using var command = source.CreateCommand(sql);
        command.AllResultTypesAreUnknown = true;
        await using var reader = await command.ExecuteReaderAsync(_stop);
        var lines = new List<string>();
        do
        {
            while (await reader.ReadAsync(_stop))
                lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : reader.GetString(i))));
        }
        while (await reader.NextResultAsync(_stop));

        return string.Join('\n', lines);
    }

    /// <summary>Once a second what the database does, to find what limits a run.</summary>
    private async Task SampleDatabaseAsync(CancellationToken stop)
    {
        const string Activity = """
            SELECT count(*) || ' active=' || count(*) FILTER (WHERE state = 'active') || ' waits=' ||
              coalesce((SELECT string_agg(w || ':' || n, ',') FROM (SELECT coalesce(wait_event_type || '.' || wait_event, 'cpu') w, count(*) n
                FROM pg_stat_activity WHERE state = 'active' AND pid <> pg_backend_pid() GROUP BY 1 ORDER BY 2 DESC LIMIT 4) t), '')
            FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
            """;
        while (!stop.IsCancellationRequested)
        {
            Console.WriteLine($"SAMPLE database {DateTime.UtcNow:HH:mm:ss} sessions={await AzureSqlAsync(Activity)}");
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        }
    }

    private ProcessStartInfo Own(string program, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(program, arguments);
        // The stream client trusts the certificate authority of this run.
        start.Environment["SSL_CERT_DIR"] = Path.Combine(Folder, "certs", "ca") + ":/etc/ssl/certs";
        return start;
    }

    private async Task<JsonNode> AzureK6Async(string script, IReadOnlyDictionary<string, string> environment, TimeSpan limit)
    {
        List<string> arguments = ["run", "--quiet", Path.Combine(AppContext.BaseDirectory, "load", script)];
        foreach (var (key, value) in environment) arguments.InsertRange(1, ["-e", $"{key}={value}"]);
        var output = await Command.RunAsync("k6", arguments, _stop, limit);
        return JsonNode.Parse(output[output.IndexOf('{', StringComparison.Ordinal)..])!;
    }

    /// <summary>
    /// Generators in apps of their own (<c>client-1</c> and so on), or beside each instance as a second container of its replica. <c>azure/lab.bicep</c>
    /// gives each of them its control port.
    /// </summary>
    private async Task<IReadOnlyList<Uri>> AzureStreamGeneratorsAsync(string clients, IReadOnlyList<string> follow)
    {
        var beside = clients == "beside";
        var addresses = new List<Uri>();
        for (var i = 1; i <= (beside ? Instances.Count : int.Parse(clients, CultureInfo.InvariantCulture)); i++)
        {
            string[] arguments = ["streams", $"bases={(beside ? "http://localhost:8080" : string.Join(',', Instances))}", $"follow={string.Join(',', follow)}"];
            var certificates = Path.Combine(Folder, "certs");
            if (beside)
                await SetAppAsync($"host-{i}", ["host"], AzureSettings("portaqor_service", $"host-{i}", "/certs"), _run, certificates, ["portal.pem", "partner.pem"], arguments);
            else
                await SetAppAsync($"client-{i}", arguments, [], _run, certificates, []);
            var address = new Uri($"http://{AppName(beside ? $"host-{i}" : $"client-{i}")}:{(beside ? 9100 : 9200) + i}");
            if (beside) await WaitReadyAsync(new Uri(AzureHost(i), "/health/ready"));
            await WaitReadyAsync(new Uri(address, "/status"));
            addresses.Add(address);
        }

        return addresses;
    }

    private async Task<Uri> AzureGeneratorAsync(string role, IEnumerable<string> options)
    {
        _processes.Add(Process.Start(Own("dotnet", [typeof(Containers).Assembly.Location, role, .. options]))!);
        var address = new Uri($"http://127.0.0.1:{ControlPort}");
        await WaitReadyAsync(new Uri(address, "/status"));
        return address;
    }

    private void StopProcesses()
    {
        foreach (var process in _processes)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
        }

        _processes.Clear();
    }

    /// <summary>
    /// Azure has no kill from outside, so the instance ends its own process. The platform starts the container again by itself, sooner than the lab
    /// does in Docker: how long an instance stays away cannot be chosen.
    /// </summary>
    private async Task AzureKillAsync(string alias)
    {
        var instance = int.Parse(alias["host-".Length..], CultureInfo.InvariantCulture);
        try
        {
            using var response = await _http.PostAsync(new Uri(AzureHost(instance), "/perf/kill"), null, _stop);
        }
        catch (HttpRequestException)
        {
            // It is gone before it answers.
        }
    }
}
