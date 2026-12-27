using System.Formats.Tar;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Portaqor.Release;

/// <summary>
/// Builds the images of <c>deploy/</c>, lists their contents with syft, compares them with the lock files, scans them with trivy, and
/// signs them with cosign in a registry that exists only while this runs.
/// </summary>
public static partial class Image
{
    private const string Registry = "registry:2";

    /// <summary>The files that build an image.</summary>
    public static IReadOnlyList<string> Dockerfiles(string root) =>
        [.. Repo.Files(root).Where(file => file.StartsWith("deploy/", StringComparison.Ordinal) && Licences.IsDockerfile(file))];

    /// <summary>Builds every image of <c>deploy/</c> with the repository as context, or looks at <paramref name="existing"/>.</summary>
    public static Report Check(string root, string? existing)
    {
        var report = new Report();
        var images = new List<(string Image, string Name)>();
        if (existing is not null) images.Add((existing, "image"));
        else
        {
            var files = Dockerfiles(root);
            if (files.Count == 0) report.NotChecked.Add("deploy/ has no Dockerfile, so there is no image to check.");
            var packages = Directory.CreateTempSubdirectory("pq-packages-").FullName;
            CopyLockedPackages(root, packages);
            // The folder is small, so it is left behind only when the run itself is ended.
            foreach (var (file, number) in files.Select((file, number) => (file, number)))
            {
                var tag = $"pq-checks-image:{number}";
                // A stage "packages" takes the place of nuget.org, so that the build restores what this machine has already restored.
                string[] context = File.ReadAllText(Path.Combine(root, file)).Contains("AS packages", StringComparison.Ordinal)
                    ? ["--build-context", "packages=" + packages] : [];
                var built = Repo.Run("docker", ["build", "-f", file, "-t", tag, .. context, "."], root, minutes: 20);
                if (built.Code != 0) report.Problems.Add($"{file} did not build: {built.Error}");
                else images.Add((tag, files.Count == 1 ? "image" : $"image-{number}"));
            }
            Directory.Delete(packages, recursive: true);
        }

        var locked = Licences.ShippedProjects(root).Select(project => Path.Combine(root, Path.GetDirectoryName(project)!, "packages.lock.json"))
            .Where(File.Exists).SelectMany(LockFile.Read).Select(package => $"{package.Name}@{package.Version}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = Licences.ShippedProjects(root).Select(project => Sbom.Identity(root, project)).ToDictionary(entry => entry.Name, entry => entry.Version, StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
        {
            var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(
                Repo.Run("docker", ["image", "inspect", "--format", "{{json .Config.Labels}}", existing], root).Success()) ?? [];
            CheckLabels(existing, labels, own["Portaqor"], Repo.Run("git", ["log", "-1", "--format=%cI"], root).Success().Trim(), report);
        }
        foreach (var (image, name) in images)
        {
            var list = ListContents(root, image, name, locked, own, report);
            Scan(root, image, report);
            SignAndAttach(root, image, list, report);
            if (existing is null) Repo.Run("docker", ["image", "rm", image], root);
        }
        return report;
    }

    /// <summary>
    /// The packages of the lock files as a folder that NuGet can restore from, so that a build in Docker needs no nuget.org. The whole package
    /// cache would be gigabytes to send.
    /// </summary>
    public static void CopyLockedPackages(string root, string target)
    {
        var cache = Licences.NuGetFolder(root);
        foreach (var package in Licences.ShippedProjects(root).Select(project => Path.Combine(root, Path.GetDirectoryName(project)!, "packages.lock.json"))
            .Where(File.Exists).SelectMany(LockFile.Read).Distinct())
        {
            var relative = Path.Combine(package.Name.ToLowerInvariant(), package.Version.ToLowerInvariant());
            if (!Directory.Exists(Path.Combine(cache, relative))) continue;
            Directory.CreateDirectory(Path.Combine(target, relative));
            foreach (var file in Directory.GetFiles(Path.Combine(cache, relative)).Where(file => Path.GetExtension(file) is ".nupkg" or ".sha512" or ".nuspec"))
                File.Copy(file, Path.Combine(target, relative, Path.GetFileName(file)), overwrite: true);
        }
    }

    /// <summary>The list of contents from syft, completed with the projects of the repository, compared with the lock files.</summary>
    private static string? ListContents(string root, string image, string name, HashSet<string> locked, Dictionary<string, string> own, Report report)
    {
        if (Tools.Find(root, "syft") is not { } syft)
        {
            report.NotChecked.Add($"{image}: no list of contents, syft was not found.");
            return null;
        }
        var folder = Path.Combine(root, "artifacts", "sbom");
        Directory.CreateDirectory(folder);
        var list = Path.Combine(folder, name + ".cdx.json");
        var quiet = new Dictionary<string, string> { ["SYFT_CHECK_FOR_APP_UPDATE"] = "false" };
        Repo.Run(syft, ["docker:" + image, "--quiet", "-o", $"cyclonedx-json={list}"], root, quiet, minutes: 15).Success();

        var document = JsonNode.Parse(File.ReadAllText(list))!;
        var (programs, notices) = ReadProgram(root, image, report);
        var projects = programs.SelectMany(file => ReadDependencies(file, "project")).Distinct().ToList();
        // Syft leaves out the libraries that the build made from projects, such as Portaqor itself.
        var listed = Sbom.Libraries(document, "nuget").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (library, version) in projects.Where(found => !listed.Contains($"{found.Name}@{found.Version}")))
            document["components"]!.AsArray().Add((JsonNode)Sbom.Component("library", library, version, $"pkg:nuget/{library}@{version}", "MIT", null));
        File.WriteAllText(list, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");

        report.Checked.Add($"{image}: {document["components"]!.AsArray().Count} contents listed in {Path.GetRelativePath(root, list)}");
        Compare(image, [.. programs.SelectMany(file => ReadDependencies(file, "package")).Distinct()], Sbom.Libraries(document, "nuget"), locked, own, report);
        CheckNotices(image, [.. programs.SelectMany(ReadShipped).Distinct()], notices, report);
        return list;
    }

    /// <summary>Every NuGet package of the programs in the image is in a lock file, in the same version, and in the list of contents.</summary>
    public static void Compare(string image, IReadOnlyList<(string Name, string Version)> packages, IReadOnlyList<string> listed,
        IReadOnlySet<string> locked, IReadOnlyDictionary<string, string> own, Report report)
    {
        var inList = listed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = report.Problems.Count;
        if (packages.Count == 0) report.Problems.Add($"{image}: no .NET program with packages was found, so nothing could be compared.");
        foreach (var (name, version) in packages)
        {
            if (!locked.Contains($"{name}@{version}")) report.Problems.Add($"{image}: {name} {version} is in the image but in no lock file.");
            if (!inList.Contains($"{name}@{version}")) report.Problems.Add($"{image}: {name} {version} is in the image but not in its list of contents.");
        }
        foreach (var (name, version) in own.Where(project => project.Key is "Portaqor" or "Portaqor.Admin"))
            if (!inList.Contains($"{name}@{version}")) report.Problems.Add($"{image}: the list of contents does not name {name} {version}.");
        if (report.Problems.Count == problems) report.Checked.Add($"{image}: all {packages.Count} NuGet packages of its programs are in the lock files and in the list");
    }

    /// <summary>
    /// The <c>.deps.json</c> files in the working folder of the image, which say what its programs were built with, and the files of the folder
    /// <c>licenses</c> beside them, by their path below it.
    /// </summary>
    private static (List<string> Programs, Dictionary<string, string> Notices) ReadProgram(string root, string image, Report report)
    {
        var folder = Repo.Run("docker", ["image", "inspect", "--format", "{{.Config.WorkingDir}}", image], root).Success().Trim().Trim('/');
        if (folder.Length == 0) folder = "app";
        var archive = Path.Combine(Path.GetTempPath(), $"pq-image-{Environment.ProcessId}.tar");
        var container = $"pq-checks-export-{Environment.ProcessId}";
        try
        {
            // The whole file system as one archive: a copy to disk would have to make its links, which Windows does not allow everybody.
            Repo.Run("docker", ["create", "--name", container, image], root).Success();
            Repo.Run("docker", ["export", "--output", archive, container], root).Success();
            using var file = File.OpenRead(archive);
            using var tar = new TarReader(file);
            var found = new List<string>();
            var notices = new Dictionary<string, string>(StringComparer.Ordinal);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.DataStream is null || !entry.Name.StartsWith(folder + "/", StringComparison.Ordinal)) continue;
                var path = entry.Name[(folder.Length + 1)..];
                var notice = path.StartsWith("licenses/", StringComparison.Ordinal);
                if (!notice && (path.Contains('/') || !path.EndsWith(".deps.json", StringComparison.Ordinal))) continue;
                using var reader = new StreamReader(entry.DataStream, leaveOpen: true);
                if (notice) notices[path["licenses/".Length..]] = reader.ReadToEnd();
                else found.Add(reader.ReadToEnd());
            }
            if (found.Count == 0) report.Problems.Add($"{image}: its working folder has no .deps.json.");
            return (found, notices);
        }
        finally
        {
            Repo.Run("docker", ["rm", "--force", "--volumes", container], root);
            File.Delete(archive);
        }
    }

    /// <summary>The packages of a <c>.deps.json</c> file that have a file in the program. A package that only names others has none.</summary>
    public static IEnumerable<(string Name, string Version)> ReadShipped(string content)
    {
        var packages = ReadDependencies(content, "package").ToHashSet();
        using var document = JsonDocument.Parse(content);
        return [.. document.RootElement.GetProperty("targets").EnumerateObject().SelectMany(target => target.Value.EnumerateObject())
            .Where(library => library.Value.EnumerateObject().Any(group => group.Name is "runtime" or "native" or "resources" or "runtimeTargets"
                && group.Value.EnumerateObject().Any(file => !file.Name.EndsWith("/_._", StringComparison.Ordinal))))
            .Select(library => (library.Name[..library.Name.LastIndexOf('/')], library.Name[(library.Name.LastIndexOf('/') + 1)..]))
            .Where(packages.Contains).Distinct()];
    }

    /// <summary>
    /// The image holds the licence of Portaqor and, for each package in it, its <c>.nuspec</c> and the text of its licence: a file of the
    /// package, or the text of each licence that the <c>.nuspec</c> names.
    /// </summary>
    public static void CheckNotices(string image, IReadOnlyList<(string Name, string Version)> packages, IReadOnlyDictionary<string, string> notices, Report report)
    {
        var problems = report.Problems.Count;
        if (!notices.ContainsKey("LICENSE")) report.Problems.Add($"{image}: it does not hold the licence of Portaqor in licenses/LICENSE.");
        foreach (var (name, version) in packages)
        {
            var folder = $"packages/{name.ToLowerInvariant()}/{version.ToLowerInvariant()}/";
            if (!notices.TryGetValue(folder + name.ToLowerInvariant() + ".nuspec", out var nuspec))
            {
                report.Problems.Add($"{image}: {name} {version} has no entry in licenses/packages.");
                continue;
            }
            if (notices.Keys.Any(path => path.StartsWith(folder, StringComparison.Ordinal) && path[folder.Length..].StartsWith("license", StringComparison.OrdinalIgnoreCase))) continue;
            var licence = XDocument.Parse(nuspec.TrimStart('\uFEFF')).Descendants().FirstOrDefault(element => element.Name.LocalName == "license");
            var named = (string?)licence?.Attribute("type") == "expression"
                ? Identifiers().Matches(licence.Value).Select(match => match.Value).Where(word => word is not ("AND" or "OR")).ToList() : [];
            if (named.Count == 0 || named.Any(identifier => !notices.ContainsKey(identifier + ".txt")))
                report.Problems.Add($"{image}: the image holds no text of the licence of {name} {version}.");
        }
        if (report.Problems.Count == problems) report.Checked.Add($"{image}: the licence and notices of all {packages.Count} NuGet packages in it are beside it");
    }

    /// <summary>
    /// The image of a release says what it is. Without these labels it has those of the image it was built on. It names no licence, because it
    /// holds the programs of a Linux distribution under licences of their own.
    /// </summary>
    public static void CheckLabels(string image, IReadOnlyDictionary<string, string> labels, string version, string committed, Report report)
    {
        var problems = report.Problems.Count;
        string Label(string name) => labels.GetValueOrDefault("org.opencontainers.image." + name) ?? "";
        if (!Label("title").Contains("Portaqor", StringComparison.Ordinal)) report.Problems.Add($"{image}: its title is '{Label("title")}'.");
        if (!Label("description").Contains("Portaqor", StringComparison.Ordinal)) report.Problems.Add($"{image}: its description is '{Label("description")}'.");
        if (Label("version") != version) report.Problems.Add($"{image}: its version is '{Label("version")}', not {version}.");
        // The date of the commit, so that the same source gives the same label.
        if (Label("created") != committed) report.Problems.Add($"{image}: it says it was created '{Label("created")}', not at the time {committed} of its commit.");
        if (Label("licenses").Length > 0) report.Problems.Add($"{image}: it claims the licence '{Label("licenses")}' for all of its content.");
        if (report.Problems.Count == problems) report.Checked.Add($"{image}: its labels name Portaqor {version}");
    }

    [GeneratedRegex("[A-Za-z0-9.+-]+")]
    private static partial Regex Identifiers();

    /// <summary>Name and version of the libraries of one kind in a <c>.deps.json</c> file.</summary>
    public static IEnumerable<(string Name, string Version)> ReadDependencies(string content, string kind)
    {
        using var document = JsonDocument.Parse(content);
        return [.. document.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == kind)
            .Select(library => (library.Name[..library.Name.LastIndexOf('/')], library.Name[(library.Name.LastIndexOf('/') + 1)..]))];
    }

    private static void Scan(string root, string image, Report report)
    {
        if (Tools.Find(root, "trivy") is not { } trivy)
        {
            report.NotChecked.Add($"{image}: its packages were not scanned, trivy was not found.");
            return;
        }
        // Trivy gets its public database when it is old. It sends nothing about the image.
        var result = Repo.Run(trivy, ["image", "--quiet", "--disable-telemetry", "--skip-version-check", "--scanners", "vuln",
            "--severity", "HIGH,CRITICAL", "--ignore-unfixed", "--exit-code", "1", image], root, minutes: 20);
        if (result.Code != 0) report.Problems.Add($"{image}: trivy found a high or critical vulnerability that has a fix, or failed: {result.Output}{result.Error}");
        else report.Checked.Add($"{image}: trivy found no high or critical vulnerability that has a fix");
    }

    /// <summary>
    /// Signs the image with a key that exists only here and attaches the list of contents, in a local registry. The signing
    /// configuration names no service, and the proxy points nowhere, so nothing can reach a transparency log or another server.
    /// </summary>
    private static void SignAndAttach(string root, string image, string? list, Report report)
    {
        var cosign = Tools.Find(root, "cosign");
        if (cosign is null || list is null || Repo.Run("docker", ["image", "inspect", Registry], root).Code != 0)
        {
            report.NotChecked.Add($"{image}: not signed and the list not attached: that needs cosign, the image {Registry} and a list of contents.");
            return;
        }
        var work = Directory.CreateTempSubdirectory("pq-cosign-").FullName;
        var container = $"pq-checks-registry-{Environment.ProcessId}";
        var environment = new Dictionary<string, string>
        {
            ["COSIGN_PASSWORD"] = "", ["TUF_ROOT"] = Path.Combine(work, "tuf"), ["HTTPS_PROXY"] = "http://127.0.0.1:9", ["HTTP_PROXY"] = "http://127.0.0.1:9",
        };
        var port = FreePort();
        // Docker reaches "localhost" by either loopback address, so the registry listens on both and on nothing else.
        Repo.Run("docker", ["run", "-d", "--rm", "--name", container, "-p", $"127.0.0.1:{port}:5000", "-p", $"[::1]:{port}:5000", Registry], root).Success();
        var target = $"localhost:{port}/portaqor/check:signing";
        try
        {
            if (!RegistryAnswers(port, TimeSpan.FromMinutes(1))) throw new InvalidOperationException("The registry did not answer within a minute.");
            Repo.Run("docker", ["tag", image, target], root).Success();
            Repo.Run("docker", ["push", "--quiet", target], root, minutes: 20).Success();
            var digests = Repo.Run("docker", ["image", "inspect", "--format", "{{range .RepoDigests}}{{println .}}{{end}}", target], root).Success();
            var reference = digests.Split('\n', StringSplitOptions.TrimEntries).Single(digest => digest.StartsWith($"localhost:{port}/", StringComparison.Ordinal));
            void Cosign(params string[] arguments) => Repo.Run(cosign, arguments, work, environment).Success();
            Cosign("generate-key-pair");
            Cosign("generate-key-pair", "--output-key-prefix", "other");
            Cosign("signing-config", "create", "--out", "offline.json");
            Cosign("sign", "--key", "cosign.key", "--signing-config", "offline.json", "-y", reference);
            Cosign("attest", "--key", "cosign.key", "--signing-config", "offline.json", "-y", "--type", "cyclonedx", "--predicate", list, reference);
            Cosign("verify", "--key", "cosign.pub", "--rekor-threshold=0", reference);
            Cosign("verify-attestation", "--key", "cosign.pub", "--rekor-threshold=0", "--type", "cyclonedx", reference);
            if (Repo.Run(cosign, ["verify", "--key", "other.pub", "--rekor-threshold=0", reference], work, environment).Code == 0)
                report.Problems.Add($"{image}: the signature was also accepted with another key.");
            else report.Checked.Add($"{image}: signed with a throwaway key, its list of contents attached, both verified, another key refused");
        }
        catch (InvalidOperationException exception)
        {
            report.Problems.Add($"{image}: signing failed: {exception.Message}");
        }
        finally
        {
            Repo.Run("docker", ["rm", "--force", "--volumes", container], root);
            Repo.Run("docker", ["image", "rm", target], root);
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>
    /// Waits until the registry on this port answers. A container that has started does not listen yet: Docker takes the connection
    /// and resets it, and a push that comes first fails.
    /// </summary>
    public static bool RegistryAnswers(int port, TimeSpan patience)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            try
            {
                using var question = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v2/");
                using var answer = client.Send(question);
                if (answer.IsSuccessStatusCode) return true;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or SocketException)
            {
                // A reset during connection setup can escape HttpClient as a SocketException.
            }
            Thread.Sleep(200);
        }
        while (watch.Elapsed < patience);
        return false;
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
