using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Portaqor.Release;

/// <summary>
/// Builds the packages twice, from two copies of the source in two folders, and checks them: the same bytes, a list of contents inside,
/// symbols that lead to the source, and the licence.
/// </summary>
public static partial class Packages
{
    /// <summary>The folder of the list of contents inside a NuGet package.</summary>
    public const string Manifest = "_manifest";

    private static readonly Guid SourceLink = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid EmbeddedSource = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");

    /// <summary>Builds into <c>artifacts/packages</c> of the repository and reports.</summary>
    public static Report Build(string root, string repository)
    {
        var report = new Report();
        var work = Directory.CreateTempSubdirectory("pq-pack-").FullName;
        try
        {
            // Two different paths, so that a path that is written into a package shows.
            var cleanCommit = CleanCommit(root);
            var first = BuildOnce(root, Path.Combine(work, "a"), repository, cleanCommit);
            var second = BuildOnce(root, Path.Combine(work, "second", "b"), repository, cleanCommit);
            var names = Directory.GetFiles(first.Out).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
            if (!names.SequenceEqual(Directory.GetFiles(second.Out).Select(Path.GetFileName).Order(StringComparer.Ordinal)))
                report.Problems.Add("The two builds made different sets of packages.");
            foreach (var name in names.Where(name => File.Exists(Path.Combine(second.Out, name!))))
            {
                if (File.ReadAllBytes(Path.Combine(first.Out, name!)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(second.Out, name!))))
                    report.Checked.Add($"{name}: the same bytes from two builds, SHA-256 {Sha256(Path.Combine(first.Out, name!))}");
                else report.Problems.Add($"{name} differs between two builds of the same source.");
            }

            var packages = Licences.NuGetFolder(root);
            foreach (var project in Sbom.PackableProjects(root))
            {
                var (id, version) = Sbom.Identity(root, project);
                var expected = Sbom.ForProject(first.Source, project, packages);
                CheckPackage(Path.Combine(first.Out, $"{id}.{version}.nupkg"), id, expected, first.Commit, report);
                CheckSymbols(Path.Combine(first.Out, $"{id}.{version}.snupkg"), first.Commit, report);
            }
            foreach (var tarball in Directory.GetFiles(first.Out, "*.tgz")) CheckTarball(tarball, Sbom.ForClient(Path.Combine(first.Source, "src", "client")), report);
            if (Directory.GetFiles(first.Out, "*.tgz").Length == 0) report.Problems.Add("The browser client made no package.");
            if (report.Problems.Count == 0) CheckConsumer(first.Source, first.Out, work, report);

            var target = Path.Combine(root, "artifacts", "packages");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(first.Out)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
        finally
        {
            Delete(work);
        }
        return report;
    }

    // Build outside the repository so the host sees no project references, central pins or previously restored Portaqor.
    private static void CheckConsumer(string source, string output, string work, Report report)
    {
        var host = Directory.CreateDirectory(Path.Combine(work, "consumer")).FullName;
        var feed = Path.Combine(work, "dependencies");
        Image.CopyLockedPackages(source, feed);
        File.Copy(Path.Combine(source, "global.json"), Path.Combine(host, "global.json"));
        var version = Sbom.Identity(source, "src/Portaqor.Admin/Portaqor.Admin.csproj").Version;
        File.WriteAllText(Path.Combine(host, "Consumer.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Portaqor.Admin" Version="[{version}]" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(host, "Program.cs"), """
            using Portaqor;
            using Portaqor.Admin;
            var builder = WebApplication.CreateBuilder(args);
            builder.AddPortaqor(p => p.AddAdmin());
            await using var app = builder.Build();
            app.MapPortaqor();
            """);
        Repo.Run("dotnet", ["restore", "--source", output, "--source", feed, "--packages", Path.Combine(work, "cache")], host).Success();
        Repo.Run("dotnet", ["run", "--no-restore", "-c", "Release"], host).Success();
        report.Checked.Add($"A clean ASP.NET Core host installed Portaqor.Admin {version} and registered both packages.");
        CheckAzureCredentials(source, output, feed, work, version, report);
        CheckTests(source, output, feed, work, version, report);
        CheckTool(output, work, version, report);
    }

    /// <summary>The default host needs no Azure packages. A second host opts in using only its own SDK and the local package feed.</summary>
    private static void CheckAzureCredentials(string source, string output, string feed, string work, string version, Report report)
    {
        var host = Directory.CreateDirectory(Path.Combine(work, "consumer-azure")).FullName;
        File.Copy(Path.Combine(source, "global.json"), Path.Combine(host, "global.json"));
        var identity = LockFile.Read(Path.Combine(source, "samples", "Sample.Host", "packages.lock.json")).Single(package => package.Name == "Azure.Identity");
        File.WriteAllText(Path.Combine(host, "Consumer.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <PortaqorAzureCredentials>true</PortaqorAzureCredentials>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Portaqor" Version="[{version}]" />
                <PackageReference Include="Azure.Identity" Version="[{identity.Version}]" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(host, "Program.cs"), """
            using Azure.Identity;
            using Microsoft.AspNetCore.Builder;
            using Portaqor;
            var builder = WebApplication.CreateBuilder(args);
            var identity = new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);
            builder.AddPortaqor(p => p.DataverseToken(identity));
            await using var app = builder.Build();
            app.MapPortaqor();
            """);
        Repo.Run("dotnet", ["restore", "--source", output, "--source", feed, "--packages", Path.Combine(work, "cache-azure")], host).Success();
        Repo.Run("dotnet", ["run", "--no-restore", "-c", "Release"], host).Success();
        report.Checked.Add("A clean ASP.NET Core host enabled the credential adapter with its own Azure.Identity reference.");
    }

    /// <summary>The tool, installed as a developer does it, starts under its short name.</summary>
    private static void CheckTool(string output, string work, string version, Report report)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "consumer-tool")).FullName;
        // Nothing else may come from another place, and the package needs nothing else.
        File.WriteAllText(Path.Combine(folder, "nuget.config"), $"""
            <configuration>
              <config><add key="globalPackagesFolder" value="{Path.Combine(work, "cache")}" /></config>
              <packageSources><clear /><add key="built" value="{output}" /></packageSources>
            </configuration>
            """);
        // The SDK remembers in the home of the user where a tool is. This one is deleted after the check, and the next check would look for it there.
        var home = new Dictionary<string, string> { ["DOTNET_CLI_HOME"] = Path.Combine(work, "home"), ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false" };
        Repo.Run("dotnet", ["new", "tool-manifest"], folder, home).Success();
        Repo.Run("dotnet", ["tool", "install", "Portaqor.Tool", "--version", version], folder, home).Success();
        if (!Repo.Run("dotnet", ["portaqor", "dev", "--help"], folder, home).Success().Contains("--dataverse", StringComparison.Ordinal))
            report.Problems.Add("The installed tool does not answer 'dotnet portaqor dev --help'.");
        else report.Checked.Add($"A clean folder installed Portaqor.Tool {version} and ran 'dotnet portaqor dev --help'.");
    }

    /// <summary>
    /// The tests of an application that knows only the NuGet packages: an operation, a job and a live scope against the fakes. Docker is not in
    /// their way: with the programs of PostgreSQL installed, they run on those.
    /// </summary>
    private static void CheckTests(string source, string output, string feed, string work, string version, Report report)
    {
        var tests = Directory.CreateDirectory(Path.Combine(work, "consumer-tests")).FullName;
        File.Copy(Path.Combine(source, "global.json"), Path.Combine(tests, "global.json"));
        File.WriteAllText(Path.Combine(tests, "ConsumerTests.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <!-- Without it, a restore also takes packages that are part of ASP.NET Core, and the local folder does not have them. -->
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <PackageReference Include="Portaqor.Testing" Version="[{version}]" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(tests, "Program.cs"), """
            using Portaqor;
            using Portaqor.Testing;

            using var late = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var cancel = late.Token;
            var copies = 0;
            void Register(PortaqorBuilder p)
            {
                p.Operation<Order, None>("order.rename").OnRecord("smp_order", order => order.Id, Privilege.Write).Allow(Rule.Roles("Order Manager")).Writes("smp_name")
                    .Handle(async (context, order, token) =>
                    {
                        await context.Record.UpdateAsync(new { smp_name = order.Name }, token);
                        await context.Live.ChangedAsync("orders", "all", token);
                        return None.Value;
                    });
                p.Job<Order, Order>("order.copy").WithoutRecord("It copies its input.").Allow(Rule.Roles("Order Manager")).StartableByPages()
                    .Handle((context, order, token) => context.StepAsync("copy", (_, _) =>
                    {
                        Interlocked.Increment(ref copies);
                        return Task.FromResult(order);
                    }, token));
                p.Scope("orders").WithoutRecord("One list for all.").Allow(Rule.Roles("Order Manager"));
            }

            await using var env = await PortaqorTestHost.StartAsync(Register,
                new PortaqorTestOptions { Prepare = (dataverse, _) => dataverse.Table("smp_Order", table => { }, name: "smp_Name") }, cancel);

            var page = env.PageClient(env.Dataverse.Contact("Ada Example", role: "Order Manager"));
            var id = env.Dataverse.Add("smp_order", new { smp_name = "one" });
            await using var live = await page.FollowAsync("orders", "all", cancel);
            await page.CallAsync<None>("order.rename", new Order(id, "two"), cancel);
            await live.NextAsync("changed", cancel);
            await using var other = await env.StartAnotherAsync(cancel);
            env.LoseWorkerAfter("copy");
            var job = await page.StartJobAsync("order.copy", new Order(id, "three"), cancel);
            var result = await job.ResultAsync<Order>(cancel);
            env.AssertNotStored("Ada Example");
            if (copies != 1 || result.Name != "three" || (string?)env.Dataverse.Find("smp_order", id)!["smp_name"] != "two") return 1;

            var answer = AccessAnswer.AllowOnly(id);
            if (answer.Kind != AccessAnswerKind.AllowOnly || answer.RecordIds.Single() != id || AccessAnswer.Deny("closed").Reason != "closed") return 2;
            var row = Row.Create("smp_order", id, new Dictionary<string, object?> { ["smp_name"] = "four" });
            await using var engine = new EngineDouble(Register);
            var copy = engine.StartJob("order.copy", new Order(row.Id, row.Get<string>("smp_name")!));
            copy.LoseWorkerAfter("copy");
            if (await copy.RunAsync(cancel) != JobState.Queued || await copy.RunAsync(cancel) != JobState.Succeeded) return 3;
            return copies == 2 && copy.Result<Order>()?.Name == "four" ? 0 : 4;

            internal sealed record Order(Guid Id, string Name);
            """);
        Repo.Run("dotnet", ["restore", "--source", output, "--source", feed, "--packages", Path.Combine(work, "cache")], tests).Success();
        Repo.Run("dotnet", ["run", "--no-restore", "-c", "Release"], tests).Success();
        report.Checked.Add($"A clean test project installed Portaqor.Testing {version} and tested an operation, live updates and worker loss in both the host and the double.");
    }

    private static (string Source, string Out, string Commit) BuildOnce(string root, string folder, string repository, string? cleanCommit)
    {
        var source = Path.Combine(folder, "src-copy");
        var output = Path.Combine(folder, "out");
        Directory.CreateDirectory(output);
        var (commit, time) = CopySource(root, source, repository, cleanCommit);
        repository = Repo.Run("git", ["config", "--get", "remote.origin.url"], source).Success().Trim();
        var lists = Path.Combine(folder, "sbom");
        var packages = Licences.NuGetFolder(root);
        var build = new Dictionary<string, string> { ["CI"] = "true" };
        foreach (var project in Sbom.PackableProjects(source))
        {
            var (id, _) = Sbom.Identity(source, project);
            Sbom.Write(Sbom.ForProject(source, project, packages), lists, id);
        }
        var client = Path.Combine(source, "src", "client");
        var clientVersion = (string)JsonNode.Parse(File.ReadAllText(Path.Combine(client, "package.json")))!["version"]!;
        // NuGet.org and npmjs.com show these files, and have nothing that their relative links lead to.
        foreach (var (folderOfReadme, version) in new[]
        {
            ("", Sbom.Identity(source, Sbom.PackableProjects(source)[0]).Version),
            ("src/Portaqor.Admin", Sbom.Identity(source, "src/Portaqor.Admin/Portaqor.Admin.csproj").Version),
            ("src/Portaqor.Testing", Sbom.Identity(source, "src/Portaqor.Testing/Portaqor.Testing.csproj").Version),
            ("src/Portaqor.Tool", Sbom.Identity(source, "src/Portaqor.Tool/Portaqor.Tool.csproj").Version),
            ("src/client", clientVersion),
        })
        {
            var readme = Path.Combine(source, folderOfReadme, "README.md");
            var revision = ReadmeRevision(source, cleanCommit, version);
            File.WriteAllText(readme, PackedReadme(File.ReadAllText(readme), folderOfReadme, repository, revision));
        }
        foreach (var project in Sbom.PackableProjects(source))
        {
            Repo.Run("dotnet", ["pack", project, "-c", "Release", "-m:2", "--nologo", "-p:ContinuousIntegrationBuild=true", $"-p:PortaqorSbomDir={lists}", "-o", output], source, build).Success();
        }
        foreach (var file in Directory.GetFiles(output, "*nupkg")) Normalize(file, time);

        Repo.Run("npm", ["ci", "--ignore-scripts", "--prefer-offline", "--no-audit", "--no-fund"], client).Success();
        Repo.Run("npm", ["run", "build"], client).Success();
        File.WriteAllText(Path.Combine(client, "dist", "portaqor-client.cdx.json"), Sbom.ForClient(client).ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
        Repo.Run("npm", ["pack", "--pack-destination", output], client).Success();
        // Keep the established GitHub release filename for scripts that download the client.
        File.Move(Path.Combine(output, $"portaqor-{clientVersion}.tgz"), Path.Combine(output, $"portaqor-client-{clientVersion}.tgz"));
        return (source, output, commit);
    }

    /// <summary>The commit for both builds. A working copy with changes or no commits uses the files on disk.</summary>
    public static string? CleanCommit(string root)
    {
        var head = Repo.Run("git", ["rev-parse", "--verify", "-q", "HEAD"], root);
        return head.Code == 0 && Repo.Run("git", ["status", "--porcelain", "--untracked-files=normal"], root).Success().Length == 0 ? head.Output.Trim() : null;
    }

    // Only a public address belongs in the copy used for SourceLink and package metadata.
    // A developer's remote can include authentication, a query or a local mirror.
    private static string? PublicRepository(string remote, bool explicitAddress = false)
    {
        if (remote.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            remote = "https://github.com/" + remote["git@github.com:".Length..];
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri)) return null;
        if (uri.Host == "github.com") return "https://github.com" + uri.AbsolutePath;
        // An explicitly configured mirror takes precedence over the default for other hosts.
        if (!explicitAddress || uri.IsFile) return null;
        return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
    }

    /// <summary>
    /// A copy of the files that Git would keep, as a repository of its own. A clean working copy keeps its commit; anything else becomes one
    /// commit with a fixed date, so that two copies are the same.
    /// </summary>
    public static (string Commit, DateTimeOffset Time) CopySource(string root, string target, string repository, string? cleanCommit)
    {
        var origin = Repo.Run("git", ["remote", "get-url", "origin"], root);
        repository = (origin.Code == 0 ? PublicRepository(origin.Output.Trim()) : null) ?? PublicRepository(repository, explicitAddress: true)
            ?? throw new InvalidOperationException("Supply a repository address with --repository.");
        if (cleanCommit is not null)
        {
            // Git can infer a branch even from a detached worktree. If that branch moves, NuGet would write different repository metadata.
            Repo.Run("git", ["clone", "-q", "--no-checkout", "-c", "core.autocrlf=false", root, target], root).Success();
            Repo.Run("git", ["checkout", "-q", "--detach", cleanCommit], target).Success();
            Repo.Run("git", ["remote", "set-url", "origin", repository], target).Success();
        }
        else
        {
            foreach (var file in Repo.Files(root))
            {
                var path = Path.Combine(target, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(Path.Combine(root, file), path);
            }
            var fixedDate = new Dictionary<string, string> { ["GIT_AUTHOR_DATE"] = "2026-01-01T00:00:00Z", ["GIT_COMMITTER_DATE"] = "2026-01-01T00:00:00Z" };
            Repo.Run("git", ["init", "-q", "-b", "main"], target).Success();
            Repo.Run("git", ["-c", "core.autocrlf=false", "add", "-A"], target).Success();
            Repo.Run("git", ["-c", "user.name=rehearsal", "-c", "user.email=rehearsal@portaqor.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "rehearsal"], target, fixedDate).Success();
            Repo.Run("git", ["remote", "add", "origin", repository], target).Success();
        }
        var commit = Repo.Run("git", ["rev-parse", "HEAD"], target).Success().Trim();
        var time = DateTimeOffset.FromUnixTimeSeconds(long.Parse(Repo.Run("git", ["show", "-s", "--format=%ct", "HEAD"], target).Success(), System.Globalization.CultureInfo.InvariantCulture));
        return (commit, time);
    }

    /// <summary>NuGet writes the time of the build into the ZIP entries. This gives every entry the time of the commit instead.</summary>
    public static void Normalize(string package, DateTimeOffset time)
    {
        var entries = new List<(string Name, byte[] Content)>();
        using (var archive = ZipFile.OpenRead(package))
        {
            foreach (var entry in archive.Entries)
            {
                using var content = new MemoryStream();
                using (var stream = entry.Open()) stream.CopyTo(content);
                entries.Add((entry.FullName, content.ToArray()));
            }
        }
        using var file = File.Create(package);
        using var target = new ZipArchive(file, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = target.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = time.ToUniversalTime();
            using var stream = entry.Open();
            stream.Write(content);
        }
    }

    /// <summary>The list inside a package names exactly the expected contents, and the package says where it comes from.</summary>
    public static void CheckPackage(string package, string id, JsonNode expected, string commit, Report report)
    {
        var name = Path.GetFileName(package);
        using var archive = ZipFile.OpenRead(package);
        CheckContents(archive, name, id, expected, report);
        using var nuspecStream = (archive.Entries.FirstOrDefault(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{name} has no nuspec.")).Open();
        var metadata = XDocument.Load(nuspecStream).Root!.Elements().Single(element => element.Name.LocalName == "metadata");
        if (id is "Portaqor.Admin" or "Portaqor.Testing")
        {
            var required = $"[{expected["metadata"]!["component"]!["version"]}]";
            var core = metadata.Descendants(metadata.Name.Namespace + "dependency").Where(element => (string?)element.Attribute("id") == "Portaqor");
            if (!core.Select(element => (string?)element.Attribute("version")).SequenceEqual([required]))
                report.Problems.Add($"{name} must depend on Portaqor {required} because it uses internal APIs.");
        }
        CheckMetadata(archive, name, metadata, commit, report);
        foreach (var assembly in archive.Entries.Where(entry => entry.FullName.EndsWith(".dll", StringComparison.Ordinal)))
        {
            using var content = Memory(assembly);
            using var reader = new PEReader(content);
            if (!reader.ReadDebugDirectory().Any(entry => entry.Type == DebugDirectoryEntryType.Reproducible)) report.Problems.Add($"{name}: {assembly.FullName} was not built to be reproducible.");
        }
    }

    private static void CheckContents(ZipArchive archive, string name, string id, JsonNode expected, Report report)
    {
        var list = archive.GetEntry($"{Manifest}/{id}.cdx.json");
        if (list is null) report.Problems.Add($"{name} holds no list of its contents.");
        else
        {
            using var stream = list.Open();
            var found = Sbom.Libraries(JsonNode.Parse(stream)!, "nuget");
            var wanted = Sbom.Libraries(expected, "nuget");
            if (!found.SequenceEqual(wanted)) report.Problems.Add($"{name}: the list of contents differs from the lock file. Missing: {string.Join(", ", wanted.Except(found))}. Too many: {string.Join(", ", found.Except(wanted))}.");
            else report.Checked.Add($"{name}: the list of contents names the {found.Count} packages of the lock file and the projects");
        }
    }

    private static void CheckMetadata(ZipArchive archive, string name, XElement metadata, string commit, Report report)
    {
        var licence = metadata.Elements().FirstOrDefault(element => element.Name.LocalName == "license");
        if (licence?.Value != "MIT") report.Problems.Add($"{name} does not say that its licence is MIT.");
        var repository = metadata.Elements().FirstOrDefault(element => element.Name.LocalName == "repository");
        if (string.IsNullOrEmpty((string?)repository?.Attribute("url")) || (string?)repository.Attribute("commit") != commit) report.Problems.Add($"{name} does not name its repository and commit.");
        if (archive.GetEntry("LICENSE") is null) report.Problems.Add($"{name} holds no text of its licence.");
        string? Field(string key) => metadata.Element(metadata.Name.Namespace + key)?.Value;
        if (Field("readme") == "README.md" && archive.GetEntry("README.md") is { Length: > 0 } readme)
            CheckReadme(name, Text(readme.Open()), report);
        else report.Problems.Add($"{name} must include README.md and name it in the manifest.");
        if (Field("icon") != "icon.png" || archive.GetEntry("icon.png") is not { Length: > 0 and < 1048576 })
            report.Problems.Add($"{name} must include a package icon smaller than 1 MiB.");
        if (!Uri.TryCreate(Field("projectUrl"), UriKind.Absolute, out var project) || project.Scheme != Uri.UriSchemeHttps)
            report.Problems.Add($"{name} needs an HTTPS project link.");
        if (string.IsNullOrWhiteSpace(Field("description")) || string.IsNullOrWhiteSpace(Field("tags")))
            report.Problems.Add($"{name} needs a description and tags.");
    }

    /// <summary>Every source file of every symbol file is inside it, or SourceLink leads to it at the commit that was built.</summary>
    public static void CheckSymbols(string package, string commit, Report report)
    {
        var name = Path.GetFileName(package);
        if (!File.Exists(package))
        {
            report.Problems.Add($"{name} was not built.");
            return;
        }
        using var archive = ZipFile.OpenRead(package);
        var files = archive.Entries.Where(entry => entry.FullName.EndsWith(".pdb", StringComparison.Ordinal)).ToList();
        if (files.Count == 0) report.Problems.Add($"{name} holds no symbols.");
        foreach (var file in files)
        {
            using var content = Memory(file);
            using var provider = MetadataReaderProvider.FromPortablePdbStream(content);
            var reader = provider.GetMetadataReader();
            var information = reader.CustomDebugInformation.Select(reader.GetCustomDebugInformation).ToList();
            var link = information.FirstOrDefault(entry => reader.GetGuid(entry.Kind) == SourceLink);
            if (link.Value.IsNil)
            {
                report.Problems.Add($"{name}: {file.FullName} has no SourceLink.");
                continue;
            }
            var map = JsonNode.Parse(reader.GetBlobBytes(link.Value))!["documents"]!.AsObject().ToDictionary(pair => pair.Key.TrimEnd('*'), pair => (string)pair.Value!);
            if (map.Values.Any(url => !url.StartsWith("https://", StringComparison.Ordinal) || !url.Contains(commit, StringComparison.Ordinal)))
                report.Problems.Add($"{name}: SourceLink does not lead to the commit that was built.");
            var embedded = information.Where(entry => reader.GetGuid(entry.Kind) == EmbeddedSource && entry.Parent.Kind == HandleKind.Document).Select(entry => (DocumentHandle)entry.Parent).ToHashSet();
            var lost = reader.Documents.Where(handle => !embedded.Contains(handle))
                .Select(handle => reader.GetString(reader.GetDocument(handle).Name))
                .Where(path => !map.Keys.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))).ToList();
            if (lost.Count > 0) report.Problems.Add($"{name}: {lost.Count} source files are neither inside nor linked, for example {lost[0]}.");
            else report.Checked.Add($"{name}: {reader.Documents.Count} source files are inside or linked");
        }
    }

    /// <summary>The list inside the package of the browser client names exactly its runtime packages.</summary>
    public static void CheckTarball(string tarball, JsonNode expected, Report report)
    {
        var name = Path.GetFileName(tarball);
        using var file = File.OpenRead(tarball);
        using var tar = new TarReader(new GZipStream(file, CompressionMode.Decompress));
        var listed = false;
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.Name == "package/README.md") CheckReadme(name, Text(entry.DataStream!), report);
            if (entry.Name != "package/dist/portaqor-client.cdx.json") continue;
            var found = JsonNode.Parse(entry.DataStream!)!;
            if (!Sbom.Libraries(found, "npm").SequenceEqual(Sbom.Libraries(expected, "npm"))) report.Problems.Add($"{name}: the list of contents differs from the lock file.");
            else report.Checked.Add($"{name}: the list of contents names {Sbom.Libraries(found, "npm").Count} runtime packages, as the lock file does");
            listed = true;
        }
        if (!listed) report.Problems.Add($"{name} holds no list of its contents.");
    }

    /// <summary>Use the release tag only when it names the commit being packed, including for annotated tags.</summary>
    public static string ReadmeRevision(string source, string? cleanCommit, string version)
    {
        // A rehearsal made from uncommitted changes has a synthetic commit only in the temporary copy.
        if (cleanCommit is null) return "main";
        var tag = $"v{version}";
        var found = Repo.Run("git", ["tag", "--points-at", cleanCommit, "--list", tag], source).Success().Trim();
        return found == tag ? tag : cleanCommit;
    }

    /// <summary>
    /// The text with each relative link made absolute, to the source on GitHub. An image gets the address of its bytes. HTML outside code is taken out,
    /// because NuGet.org shows it as text.
    /// </summary>
    /// <param name="text">A Markdown file of the repository.</param>
    /// <param name="folder">Its folder from the root of the repository, "" for the root.</param>
    /// <param name="repository">Address of the repository on GitHub, as Git has it.</param>
    /// <param name="revision">The release tag, the source commit or main for a local rehearsal.</param>
    public static string PackedReadme(string text, string folder, string repository, string revision)
    {
        var name = repository.Replace("git@github.com:", "https://github.com/", StringComparison.Ordinal).TrimEnd('/');
        if (name.EndsWith(".git", StringComparison.Ordinal)) name = name[..^4];
        name = new Uri(name).AbsolutePath.Trim('/');
        return Links(WithoutHtml(text), (target, isImage) =>
        {
            // "Uri" resolves "../" as a browser does.
            var path = new Uri(new Uri($"https://root/{(folder.Length == 0 ? "" : folder + "/")}"), target);
            var from = isImage ? $"https://raw.githubusercontent.com/{name}/{revision}" : $"https://github.com/{name}/blob/{revision}";
            return from + path.PathAndQuery + path.Fragment;
        });
    }

    /// <summary>The links of a Markdown file that lead nowhere once the file is away from the repository.</summary>
    public static IReadOnlyList<string> RelativeLinks(string text)
    {
        var found = new List<string>();
        Links(text, (target, _) =>
        {
            found.Add(target);
            return target;
        });
        return found;
    }

    private static void CheckReadme(string package, string text, Report report)
    {
        var links = RelativeLinks(text);
        if (links.Count > 0) report.Problems.Add($"{package}: its README has relative links, which its page cannot follow: {string.Join(", ", links)}.");
        else report.Checked.Add($"{package}: every link of its README is absolute");
        var html = Html(text);
        if (html.Count > 0) report.Problems.Add($"{package}: its README has HTML, which NuGet.org shows as text: {string.Join(", ", html)}.");
        else report.Checked.Add($"{package}: its README has no HTML outside code");
    }

    /// <summary>The HTML of a Markdown file outside code.</summary>
    public static IReadOnlyList<string> Html(string text)
    {
        var found = new List<string>();
        OutsideCode(text, HtmlStart(), match =>
        {
            found.Add(match.Value.Trim());
            return match.Value;
        });
        return found;
    }

    /// <summary>The words between two tags stay. An image goes with the space behind it, so that a heading does not begin with one.</summary>
    private static string WithoutHtml(string text) => OutsideCode(text, HtmlTag(), match => match.Value.StartsWith("<br", StringComparison.OrdinalIgnoreCase) ? " " : "");

    /// <summary>Gives every relative link outside code to <paramref name="change"/>, with whether it is shown as an image.</summary>
    private static string Links(string text, Func<string, bool, string> change) => OutsideCode(text, Link(), match =>
    {
        var target = match.Groups["target"];
        if (target.Value.StartsWith('#') || Uri.TryCreate(target.Value, UriKind.Absolute, out var absolute) && !absolute.IsFile) return match.Value;
        var isImage = match.Groups["image"].Success || match.Value.StartsWith("src=", StringComparison.Ordinal);
        return string.Concat(match.Value.AsSpan(0, target.Index - match.Index), change(target.Value, isImage), match.Value.AsSpan(target.Index - match.Index + target.Length));
    });

    private static string OutsideCode(string text, Regex pattern, Func<Match, string> change)
    {
        string? fence = null;
        var lines = text.Split('\n');
        for (var line = 0; line < lines.Length; line++)
        {
            var start = lines[line].TrimStart();
            if (fence is not null)
            {
                if (start.StartsWith(fence, StringComparison.Ordinal)) fence = null;
                continue;
            }

            fence = OpeningFence(start);
            if (fence is null)
                // Between backticks it is an example.
                lines[line] = pattern.Replace(lines[line], match => lines[line].AsSpan(0, match.Index).Count('`') % 2 == 1 ? match.Value : change(match));
        }
        return string.Join('\n', lines);
    }

    private static string? OpeningFence(string start)
    {
        if (start.StartsWith("```", StringComparison.Ordinal)) return "```";
        return start.StartsWith("~~~", StringComparison.Ordinal) ? "~~~" : null;
    }

    // Inline links and images, a definition of a reference, and the two HTML attributes.
    [GeneratedRegex("""(?:(?<image>!)?\[[^\]]*\]\(|^\s*\[[^\]]+\]:\s+|(?:src|href)=")(?<target>[^)\s"]+)""")]
    private static partial Regex Link();

    private const string Elements = "a|abbr|b|blockquote|br|center|code|dd|del|details|div|dl|dt|em|figcaption|figure|font|h[1-6]|hr|i|img|ins|kbd|li|ol|p|picture|pre|q|s|samp|small|source|span|strike|strong|sub|summary|sup|svg|table|tbody|td|tfoot|th|thead|tr|tt|u|ul|var|video";

    // A whole tag or comment of one line. An address between angle brackets is Markdown, and List<T> is neither.
    [GeneratedRegex("<img\\s(?:[^>\"]|\"[^\"]*\")*> ?|<!--.*?-->|</?(?:" + Elements + ")(?:\\s(?:[^>\"]|\"[^\"]*\")*)?/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    // Also one that goes on in the next line.
    [GeneratedRegex("<!--.*|</?(?:" + Elements + ")(?:[\\s/>].*|$)", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlStart();

    private static string Text(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static MemoryStream Memory(ZipArchiveEntry entry)
    {
        var content = new MemoryStream();
        using (var stream = entry.Open()) stream.CopyTo(content);
        content.Position = 0;
        return content;
    }

    /// <summary>The SHA-256 of a file, in small letters.</summary>
    public static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static void Delete(string folder)
    {
        // Git marks its objects read-only, and then Windows does not delete them.
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }
}
