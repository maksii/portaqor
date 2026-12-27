using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>Exercise the published host and client through a rolling upgrade and rollback on the new schema.</summary>
public sealed partial class ComposeTests
{
    private static readonly JsonElement Release = JsonElement.Parse(File.ReadAllText(Repository.PathOf("eng", "upgrade-baseline.json")));
    private static readonly string ReleasedImage = Release.GetProperty("image").GetString()!;
    private static readonly string ReleasedVersion = Release.GetProperty("version").GetString()!;

    /// <summary>As the instances name it, with a suffix of a pre-release and without the commit.</summary>
    private static readonly string Current = typeof(PortaqorBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    /// <summary>Holds the files that choose the image of each service.</summary>
    private string? _folder;

    [Fact]
    public async Task The_previous_release_is_upgraded_and_stepped_back_under_load_without_a_failed_call()
    {
        _files = ["compose.yml"];
        var client = await RequireReleaseAsync();
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade", "client");
        // The previous release runs: its image made the database, and its client is on the portals.
        await UseAsync(client, upgrade: ReleasedImage, hostA: ReleasedImage, hostB: ReleasedImage);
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
        var ready = await LoadSaysAsync(load, "ready ", TimeSpan.FromMinutes(2));
        var import = Guid.Parse(ready["ready ".Length..]);
        var state = $"SELECT state FROM portaqor.job WHERE id = '{import}' AND job_type = 'orders.import'";

        await StepAsync(load, "old", ReleasedVersion, ReleasedVersion);
        Assert.Equal("waiting", await QueryAsync(state));
        Assert.Equal("1,2,3", await QueryAsync("SELECT string_agg(version::text, ',' ORDER BY version) FROM portaqor.schema_version"));

        // The database first, while the previous release serves. "run" leaves the hosts alone.
        await UseAsync(client, upgrade: _image, hostA: ReleasedImage, hostB: ReleasedImage);
        await BusyAsync(load, "upgrade");
        var upgraded = await ComposeAsync(TimeSpan.FromMinutes(3), "run", "--rm", "--no-deps", "upgrade");
        Assert.Contains("0004_audit_job_index.sql is applied.", upgraded, StringComparison.Ordinal);
        Assert.Contains("0005_job_resubmission.sql is applied.", upgraded, StringComparison.Ordinal);
        Assert.Contains("0006_live_presence.sql is applied.", upgraded, StringComparison.Ordinal);
        Assert.Contains("0007_live_presence_index.sql is applied.", upgraded, StringComparison.Ordinal);
        await StepAsync(load, "upgrade", ReleasedVersion, ReleasedVersion);

        // One instance after the other. Each step waits until the new one answers before the next one is touched.
        await ReplaceAsync(load, client, "mixed", "host-b", hostA: ReleasedImage, hostB: _image);
        await ReplaceAsync(load, client, "new", "host-a", hostA: _image, hostB: _image);

        // Only the new hosts can resume the import that the released hosts left waiting.
        Assert.Equal("waiting", await QueryAsync(state));
        await DockerAsync("exec", load, "touch", "/tmp/signal/approve");
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", await QueryAsync(state)), TimeSpan.FromMinutes(2));
        var versions = await QueryAsync($"""
            SELECT split_part(i.version, '+', 1)
              FROM portaqor.job_timeline t JOIN portaqor.instance i ON i.id = (t.detail->>'worker')::uuid
             WHERE t.job_id = '{import}' AND t.kind = 'started' ORDER BY t.seq
            """);
        Assert.Equal([ReleasedVersion, Current], versions.Split('\n').Distinct());

        // The step back, the same way, on the new schema.
        await ReplaceAsync(load, client, "back-mixed", "host-a", hostA: ReleasedImage, hostB: _image);
        await ReplaceAsync(load, client, "back", "host-b", hostA: ReleasedImage, hostB: ReleasedImage);

        await DockerAsync("exec", load, "touch", "/tmp/signal/stop");
        var line = await LoadSaysAsync(load, "REPORT ", TimeSpan.FromMinutes(6));
        using var report = JsonDocument.Parse(line["REPORT ".Length..]);
        var root = report.RootElement;
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        var proxy = await ComposeAsync(TimeSpan.FromMinutes(1), "logs", "--no-log-prefix", "--no-color", "proxy");
        var repeated = proxy.Split('\n').Count(text => text.Contains("\" 502 ", StringComparison.Ordinal) || text.Contains("\" 503 ", StringComparison.Ordinal));
        TestContext.Current.TestOutputHelper?.WriteLine($"Answers 502 and 503 of the proxy, which the client repeated: {repeated}");

        // Nothing failed that a page would have seen, and the pages used the client of the previous release against both versions.
        Assert.Equal("[]", root.GetProperty("failures").GetRawText());
        Assert.Equal("[]", root.GetProperty("pageErrors").GetRawText());
        Assert.True(root.GetProperty("stillLive").GetBoolean(), "The stream that was opened before the upgrade delivers nothing any more.");
        Assert.Equal([ReleasedVersion], root.GetProperty("clientVersions").EnumerateArray().Select(value => value.GetString()));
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
        TestContext.Current.TestOutputHelper?.WriteLine($"{started} imports. Import {import} ran on {ReleasedVersion} and {Current}.");
    }

    /// <summary>The sample pages with the client of the previous release, on the new version: cases, files, live updates and imports.</summary>
    [Fact]
    public async Task The_browser_client_of_the_previous_release_works_with_the_pages_of_the_new_server()
    {
        _files = ["compose.yml"];
        var client = await RequireReleaseAsync();
        await ComposeAsync(TimeSpan.FromMinutes(10), "build", "upgrade", "client");
        await UseAsync(client, upgrade: _image, hostA: _image, hostB: _image);
        await ComposeAsync(TimeSpan.FromMinutes(6), "up", "-d", "--wait");
        await WaitForVersionsAsync(Current, Current);
        // The portals serve the file of the previous release, not the one of this tree.
        Assert.Contains($"@portaqor/client {ReleasedVersion}", await ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "mirage", "sh", "-c", "head -c 200 /client/portaqor-client-*.js"), StringComparison.Ordinal);

        // The status specs are left out: they read the logs of the services, which the browser in its container cannot.
        await BrowseAsync("journey.spec", "import.spec", "work.spec", "notifications.spec");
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

    private static string VersionOf(string image) => image == ReleasedImage ? ReleasedVersion : Current;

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
                  FROM portaqor.job WHERE job_type = 'orders.import'
                """);
            return states == "t|t|t";
        }, TimeSpan.FromSeconds(60), $"running, queued and waiting imports before {step} ({states})");
    }

    /// <summary>The instances have the expected versions, and the load goes on for some finished imports more.</summary>
    private async Task StepAsync(string load, string step, params string[] versions)
    {
        await DockerAsync("exec", load, "sh", "-c", $"echo {step} > /tmp/signal/phase");
        var since = await QueryAsync("SELECT now()");
        await WaitForVersionsAsync(versions);
        await Eventually.TrueAsync(
            async () => await QueryAsync($"SELECT count(*) >= 3 FROM portaqor.job WHERE job_type = 'orders.import' AND state = 'succeeded' AND finished_at > '{since}'") == "t",
            TimeSpan.FromMinutes(2), $"three finished imports during {step}");
    }

    private async Task WaitForVersionsAsync(params string[] versions)
    {
        // Count both workers even when they run the same release.
        var expected = string.Join(',', versions.Order(StringComparer.Ordinal));
        await Eventually.PassesAsync(async () => Assert.Equal(expected, await QueryAsync(
            "SELECT string_agg(split_part(version, '+', 1), ',' ORDER BY split_part(version, '+', 1)) FROM portaqor.instance WHERE stopped_at IS NULL AND seen_at > now() - interval '20 seconds'")),
            TimeSpan.FromSeconds(60));
    }

    private Task<string> QueryAsync(string sql) =>
        ComposeAsync(TimeSpan.FromMinutes(1), "exec", "-T", "postgres", "psql", "-U", "postgres", "-d", "portaqor", "-v", "ON_ERROR_STOP=1", "-Atc", sql);

    private static async Task<string> LoadSaysAsync(string load, string start, TimeSpan within)
    {
        string? line = null;
        await Eventually.TrueAsync(async () =>
        {
            // In this order. A load that writes its last line and ends between the two questions would look like one that ended early.
            var isRunning = await DockerAsync("inspect", "-f", "{{.State.Running}}", load) == "true";
            var log = await DockerAsync("logs", load);
            line = log.Split('\n').SingleOrDefault(text => text.StartsWith(start, StringComparison.Ordinal));
            if (line is not null) return true;
            if (!isRunning) Assert.Fail($"The load ended early:\n{log}");
            return false;
        }, within, $"'{start}' of the load");
        return line!;
    }

    /// <summary>Which image each part runs, and the client of the previous release on the portals, written over deploy/compose.yml.</summary>
    private async Task UseAsync(string client, string upgrade, string hostA, string hostB)
    {
        // Rosetta needs a temporary file to run the published AMD64 image on Apple Silicon.
        // Keep the root filesystem read-only and the scratch space in memory.
        static string Platform(string image) => image == ReleasedImage
            ? ", platform: linux/amd64, tmpfs: [ \"/tmp:size=16m,mode=1777,noexec,nosuid,nodev\" ]"
            : "";
        var file = Path.Combine(_folder!, $"images-{Guid.NewGuid():N}.yml");
        await File.WriteAllTextAsync(file, $$"""
            services:
              upgrade: { image: "{{upgrade}}"{{Platform(upgrade)}}, pull_policy: never, build: !reset null }
              host-a: { image: "{{hostA}}"{{Platform(hostA)}}, cpus: 2 }
              host-b: { image: "{{hostB}}"{{Platform(hostB)}}, cpus: 2 }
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

    /// <summary>Mount only the module from the verified release archive, even if the cache holds several clients.</summary>
    private async Task<string> RequireReleaseAsync()
    {
        await RequireAsync();
        if (Run(TimeSpan.FromMinutes(1), "image", "inspect", ReleasedImage).Code != 0)
            Requirement.Missing($"Run bash eng/install-baseline.sh to pull {ReleasedImage}.");

        var cache = Environment.GetEnvironmentVariable("PORTAQOR_BASELINE");
        if (string.IsNullOrEmpty(cache)) cache = Repository.PathOf(".portaqor", "baseline");
        var name = $"portaqor-client-{ReleasedVersion}";
        var package = Path.Combine(cache, $"{name}.tgz");
        if (!File.Exists(package)) Requirement.Missing($"Run bash eng/install-baseline.sh to install {package}.");
        var bytes = await File.ReadAllBytesAsync(package, Token);
        Assert.Equal(Release.GetProperty("clientSha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using var tar = new TarReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress));
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.Name != $"package/dist/{name}.js") continue;
            _folder = Directory.CreateTempSubdirectory("pq-upgrade-").FullName;
            var client = Directory.CreateDirectory(Path.Combine(_folder, "client")).FullName;
            await using var module = File.Create(Path.Combine(client, $"{name}.js"));
            await entry.DataStream!.CopyToAsync(module, Token);
            return client;
        }

        throw new InvalidDataException($"Missing {name}.js in {package}.");
    }
}
