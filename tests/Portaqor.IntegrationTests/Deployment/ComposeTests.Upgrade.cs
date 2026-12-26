using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>
/// Upgrade and step back with the compose system of <c>deploy</c>, from the frozen preview 0.9.0-preview.1: its image, and the browser client that its
/// portals serve. <c>PORTAQOR_BASELINE</c> names the folder of the preview, by default <c>.portaqor/baseline</c> here or above; <c>none</c> says
/// that there is no preview to start from.
/// </summary>
public sealed partial class ComposeTests
{
    private const string PreviewImage = "portaqor-sample:0.9.0-preview.1";
    private const string Preview = "0.9.0-preview.1";

    /// <summary>As the instances name it, with a suffix of a pre-release and without the commit.</summary>
    private static readonly string Current = typeof(PortaqorBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    /// <summary>Holds the files that choose the image of each service.</summary>
    private string? _folder;

    [Fact]
    public async Task The_preview_is_upgraded_and_stepped_back_under_load_without_a_failed_call()
    {
        var client = await RequirePreviewAsync();
        _files = ["compose.yml"];
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade", "client");
        // The preview runs: its image made the database, and its client is on the portals.
        await UseAsync(client, upgrade: PreviewImage, hostA: PreviewImage, hostB: PreviewImage);
        await ComposeAsync(TimeSpan.FromMinutes(6), "up", "-d", "--wait");

        var load = $"{_project}-load";
        _sniffers.Add(load);
        await DockerAsync(
            [
                "run", "-d", "--name", load, "--network", $"container:{Container("net")}", "--init", "--ipc", "host", "--cpus", "2",
                "-v", $"{Repository.Root}:/repo:ro", "-v", $"{_project}_work:/workspace/demo:ro", "-v", $"{_project}_keys:/keys:ro",
                "-e", $"SAMPLE_PORTS={Ports}", "-e", "SAMPLE_ENVIRONMENT=/workspace/demo/environment.json", "-e", "NODE_EXTRA_CA_CERTS=/keys/ca/mirage.pem",
                await PlaywrightImageAsync(), "sh", "-c", "mkdir -p /tmp/signal && exec node /repo/tests/Portaqor.IntegrationTests/Deployment/upgrade-load.mjs",
            ]);
        await LoadSaysAsync(load, "ready", TimeSpan.FromMinutes(2));

        await StepAsync(load, "old", Preview);

        // The database first, while the preview serves. "run" leaves the hosts alone.
        await UseAsync(client, upgrade: _image, hostA: PreviewImage, hostB: PreviewImage);
        await BusyAsync(load, "upgrade");
        var upgraded = await ComposeAsync(TimeSpan.FromMinutes(3), "run", "--rm", "--no-deps", "upgrade");
        Assert.Contains("0002_job_input_id.sql is applied.", upgraded, StringComparison.Ordinal);
        await StepAsync(load, "upgrade", Preview);

        // One instance after the other. Each step waits until the new one answers before the next one is touched.
        await ReplaceAsync(load, client, "mixed", "host-b", hostA: PreviewImage, hostB: _image);
        await ReplaceAsync(load, client, "new", "host-a", hostA: _image, hostB: _image);
        // The step back, the same way, on the new schema.
        await ReplaceAsync(load, client, "back-mixed", "host-a", hostA: PreviewImage, hostB: _image);
        await ReplaceAsync(load, client, "back", "host-b", hostA: PreviewImage, hostB: PreviewImage);

        await DockerAsync("exec", load, "touch", "/tmp/signal/stop");
        await LoadSaysAsync(load, "REPORT ", TimeSpan.FromMinutes(6));
        var line = (await DockerAsync("logs", load)).Split('\n').Single(text => text.StartsWith("REPORT ", StringComparison.Ordinal));
        using var report = JsonDocument.Parse(line["REPORT ".Length..]);
        var root = report.RootElement;
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        var proxy = await ComposeAsync(TimeSpan.FromMinutes(1), "logs", "--no-log-prefix", "--no-color", "proxy");
        var repeated = proxy.Split('\n').Count(text => text.Contains("\" 502 ", StringComparison.Ordinal) || text.Contains("\" 503 ", StringComparison.Ordinal));
        TestContext.Current.TestOutputHelper?.WriteLine($"Answers 502 and 503 of the proxy, which the client repeated: {repeated}");

        // Nothing failed that a page would have seen, and the pages used the client of the preview against both versions.
        Assert.Equal("[]", root.GetProperty("failures").GetRawText());
        Assert.Equal("[]", root.GetProperty("pageErrors").GetRawText());
        Assert.True(root.GetProperty("stillLive").GetBoolean(), "The stream that was opened before the upgrade delivers nothing any more.");
        Assert.Equal([Preview], root.GetProperty("clientVersions").EnumerateArray().Select(value => value.GetString()));
        var calls = root.GetProperty("calls").EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetInt32());
        foreach (var step in (string[])["old", "upgrade", "mixed", "new", "back-mixed", "back"]) Assert.True(calls.GetValueOrDefault(step) > 0, $"No call during {step}.");

        // Every job was done, and everything that a page wrote is there exactly once.
        Assert.Equal("[]", root.GetProperty("unfinishedAtEnd").GetRawText());
        Assert.Equal("[]", root.GetProperty("notSucceeded").GetRawText());
        foreach (var table in (string[])["cases", "comments", "orders"])
        {
            var counted = root.GetProperty(table);
            Assert.True(counted.GetProperty("expected").GetInt32() > 0, table);
            Assert.Equal(("[]", "[]"), (counted.GetProperty("missing").GetRawText(), counted.GetProperty("twice").GetRawText()));
        }

        // Every import that a page started is one job, also those that waited through all steps.
        var started = root.GetProperty("jobs").GetArrayLength();
        Assert.Equal($"{started}|succeeded", await QueryAsync("SELECT count(*), string_agg(DISTINCT state, ',') FROM portaqor.job WHERE job_type = 'orders.import'"));
        // Jobs went on across versions: an attempt on one version, the next one on the other.
        var crossed = await QueryAsync("""
            SELECT count(*) FROM (
                SELECT t.job_id FROM portaqor.job_timeline t JOIN portaqor.instance i ON i.id = (t.detail->>'worker')::uuid
                 WHERE t.kind = 'started' GROUP BY t.job_id HAVING count(DISTINCT split_part(i.version, '+', 1)) = 2) x
            """);
        Assert.True(int.Parse(crossed, CultureInfo.InvariantCulture) > 0, "No job ran on both versions.");
        TestContext.Current.TestOutputHelper?.WriteLine($"{started} imports, {crossed} jobs ran on both versions.");
    }

    /// <summary>The sample pages with the client of the preview, on the new version: cases, files, live updates and imports.</summary>
    [Fact]
    public async Task The_browser_client_of_the_preview_works_with_the_pages_of_the_new_server()
    {
        var client = await RequirePreviewAsync();
        _files = ["compose.yml"];
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade", "client");
        await UseAsync(client, upgrade: _image, hostA: _image, hostB: _image);
        await ComposeAsync(TimeSpan.FromMinutes(6), "up", "-d", "--wait");
        // The portals serve the file of the preview, not the one of this tree.
        Assert.Contains($"@portaqor/client {Preview}", await ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "mirage", "sh", "-c", "head -c 200 /client/portaqor-client-*.js"), StringComparison.Ordinal);

        // The status specs are left out: they read the logs of the services, which the browser in its container cannot.
        await BrowseAsync("journey.spec", "import.spec", "work.spec");
    }

    /// <summary>
    /// Replaces one instance, as the upgrade guide says, while imports run, wait and queue: the next step comes when the new instance is ready
    /// and has checked its environments. Until then the proxy sends it nothing, like a balancer that follows <c>/health/ready</c>.
    /// </summary>
    private async Task ReplaceAsync(string load, string client, string step, string service, string hostA, string hostB)
    {
        await UseAsync(client, _image, hostA, hostB);
        await BusyAsync(load, step);
        await RouteAsync(service, isRouted: false);
        await ComposeAsync(TimeSpan.FromMinutes(3), "up", "-d", "--no-deps", "--wait", service);
        var log = "";
        try
        {
            await Eventually.TrueAsync(
                async () => (log = await ComposeAsync(TimeSpan.FromMinutes(1), "logs", "--no-color", service)).Contains("All startup checks succeeded.", StringComparison.Ordinal),
                TimeSpan.FromMinutes(5), $"the startup checks of the new {service} during {step}");
        }
        catch (Exception exception) when (!Token.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{exception.Message} The end of its log:\n{log[Math.Max(0, log.Length - 6000)..]}", exception);
        }

        // A proxy that was started again meanwhile would have read its template again.
        Assert.Contains(" down ", await ProxySettingsAsync(), StringComparison.Ordinal);
        await RouteAsync(service, isRouted: true);
        await StepAsync(load, step, VersionOf(hostA), VersionOf(hostB));
    }

    /// <summary>nginx has no health checks of its own, so the rehearsal takes an instance out of it and puts it back.</summary>
    private Task<string> RouteAsync(string service, bool isRouted)
    {
        var port = service == "host-a" ? 9001 : 9002;
        return ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "proxy", "sh", "-c",
            $@"sed -i -E 's/(server 127\.0\.0\.1:{port})( down)? /\1{(isRouted ? "" : " down")} /' /etc/nginx/conf.d/default.conf && nginx -s reload");
    }

    private Task<string> ProxySettingsAsync() => ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "proxy", "cat", "/etc/nginx/conf.d/default.conf");

    private static string VersionOf(string image) => image == PreviewImage ? Preview : Current;

    /// <summary>Names the step for the load, asks for a burst of imports and waits until some run, some queue and some wait.</summary>
    private async Task BusyAsync(string load, string step)
    {
        await DockerAsync("exec", load, "sh", "-c", $"echo {step} > /tmp/signal/phase && touch /tmp/signal/burst");
        var states = "";
        await Eventually.TrueAsync(async () =>
        {
            states = await QueryAsync("""
                SELECT count(*) FILTER (WHERE state = 'running') > 0, count(*) FILTER (WHERE state = 'queued') > 0,
                       count(*) FILTER (WHERE state = 'waiting') > 0
                  FROM portaqor.job
                """);
            return states == "t|t|t";
        }, TimeSpan.FromSeconds(60), $"running, queued and waiting imports before {step} ({states})");
    }

    /// <summary>The instances have the expected versions, and the load goes on for some finished imports more.</summary>
    private async Task StepAsync(string load, string step, params string[] versions)
    {
        await DockerAsync("exec", load, "sh", "-c", $"echo {step} > /tmp/signal/phase");
        var since = await QueryAsync("SELECT now()");
        var expected = string.Join(',', versions.Distinct().Order(StringComparer.Ordinal));
        await Eventually.PassesAsync(async () => Assert.Equal(expected, await QueryAsync(
            "SELECT string_agg(DISTINCT split_part(version, '+', 1), ',' ORDER BY split_part(version, '+', 1)) FROM portaqor.instance WHERE stopped_at IS NULL AND seen_at > now() - interval '20 seconds'")),
            TimeSpan.FromSeconds(60));
        await Eventually.TrueAsync(
            async () => int.Parse(await QueryAsync($"SELECT count(*) FROM portaqor.job WHERE state = 'succeeded' AND finished_at > '{since}'"), CultureInfo.InvariantCulture) >= 3,
            TimeSpan.FromMinutes(2), $"three finished imports during {step}");
    }

    private Task<string> QueryAsync(string sql) =>
        ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "postgres", "psql", "-U", "postgres", "-d", "portaqor", "-v", "ON_ERROR_STOP=1", "-Atc", sql);

    private static async Task LoadSaysAsync(string load, string start, TimeSpan within)
    {
        await Eventually.TrueAsync(async () =>
        {
            // In this order. A load that writes its last line and ends between the two questions would look like one that ended early.
            var isRunning = await DockerAsync("inspect", "-f", "{{.State.Running}}", load) == "true";
            var log = await DockerAsync("logs", load);
            if (log.Split('\n').Any(text => text.StartsWith(start, StringComparison.Ordinal))) return true;
            if (!isRunning) Assert.Fail($"The load ended early:\n{log}");
            return false;
        }, within, $"'{start}' of the load");
    }

    /// <summary>Which image each part runs, and the client of the preview on the portals, written over deploy/compose.yml.</summary>
    private async Task UseAsync(string client, string upgrade, string hostA, string hostB)
    {
        var file = Path.Combine(_folder ??= Directory.CreateTempSubdirectory("pq-upgrade-").FullName, $"images-{Guid.NewGuid():N}.yml");
        await File.WriteAllTextAsync(file, $$"""
            services:
              upgrade: { image: "{{upgrade}}", pull_policy: never, build: !reset null }
              host-a: { image: "{{hostA}}", cpus: 2 }
              host-b: { image: "{{hostB}}", cpus: 2 }
              postgres: { cpus: 2 }
              mirage:
                cpus: 2
                volumes:
                  - type: bind
                    source: "{{client.Replace('\\', '/')}}"
                    target: /client
                    read_only: true
            """, Token);
        _files = ["compose.yml", file];
    }

    private static async Task<string> PlaywrightImageAsync()
    {
        var package = Repository.PathOf("src", "client", "node_modules", "@playwright", "test", "package.json");
        if (!File.Exists(package)) Requirement.Missing("Run 'npm ci' in src/client first. The browser tests use the Playwright that is locked there.");
        return $"mcr.microsoft.com/playwright:v{JsonElement.Parse(await File.ReadAllTextAsync(package, Token)).GetProperty("version").GetString()}-noble";
    }

    /// <summary>The folder of the client of the preview, with its image loaded.</summary>
    private static async Task<string> RequirePreviewAsync()
    {
        await RequireAsync();
        var configured = Environment.GetEnvironmentVariable("PORTAQOR_BASELINE");
        if (configured == "none") Assert.Skip("Declared: there is no preview to upgrade from.");
        var baseline = configured;
        for (var folder = new DirectoryInfo(Repository.Root); baseline is null or "" && folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, ".portaqor", "baseline");
            if (Directory.Exists(candidate)) baseline = candidate;
        }

        if (baseline is null or "" || !Directory.Exists(Path.Combine(baseline, "client")))
            Requirement.Missing($"The preview {Preview} is not here. Set PORTAQOR_BASELINE to its folder, or to none.");
        if (Run(TimeSpan.FromMinutes(1), "image", "inspect", PreviewImage).Code != 0)
        {
            var image = Path.Combine(baseline, "image.tar.gz");
            if (!File.Exists(image)) Requirement.Missing($"The image {PreviewImage} is not here.");
            await DockerAsync("load", "-i", image);
        }

        return Path.Combine(baseline, "client");
    }
}
