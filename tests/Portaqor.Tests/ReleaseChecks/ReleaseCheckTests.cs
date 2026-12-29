using Portaqor.Release;
using Portaqor.TestKit;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Portaqor.Tests.ReleaseChecks;

/// <summary>The checks of <c>eng/Release</c> pass on the repository, and each of them fails on what it is meant to find.</summary>
public sealed class ReleaseCheckTests : IDisposable
{
    private static readonly string[] Allowed = ["MIT", "Apache-2.0", "BSD-3-Clause"];
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-release-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void The_repository_holds_nothing_of_Paqvilo()
    {
        var paqvilo = Copies.FindPaqvilo(Repository.Root);
        if (paqvilo is null) Requirement.Missing("Paqvilo was not found. docs/guides/paqvilo.md says how to get it.");

        Assert.Empty(Copies.Find(Repository.Root, Repo.Files(Repository.Root), paqvilo));
    }

    [Fact]
    public void The_npm_entry_point_in_bin_is_checked_for_copies()
    {
        const string package = "repo/.portaqor/simulator/node_modules/paqvilo";
        var code = $"console.log('{new string('x', 120)}');";
        Write($"{package}/bin/paqvilo.mjs", code);
        Write("repo/tests/cli.mjs", code);

        var directory = Path.GetFullPath(Folder(package));
        Assert.Equal(directory, Copies.FindPaqvilo(Folder("repo/tests"), ""));
        var found = Assert.Single(Copies.Find(Folder("repo"), ["tests/cli.mjs"], directory));
        Assert.Equal("tests/cli.mjs", found.File);
        Assert.Contains("whole file", found.What, StringComparison.Ordinal);
    }

    [Fact]
    public void An_explicit_Paqvilo_path_never_falls_back_to_the_default_package()
    {
        const string program = "other/bin/paqvilo.mjs";
        Write("repo/.portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs", "");
        Write($"repo/{program}", "");
        var root = Folder("repo");
        var expected = Path.Combine(root, "other");
        Assert.Equal(expected, Copies.FindPaqvilo(root, program));
        Assert.Equal(expected, Copies.FindPaqvilo(root, Path.Combine(root, program)));
        Assert.Equal(expected, Copies.FindPaqvilo(root, Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(root, program))));
        Assert.Null(Copies.FindPaqvilo(root, "missing/bin/paqvilo.mjs"));
    }

    [Fact]
    public void The_repository_holds_no_private_name()
    {
        var names = PrivateNames.Load(Repository.Root);
        // A build without the list, such as one of a fork, says so. Otherwise a missing list is a missing requirement.
        if (names.Sources.Count == 0 && Environment.GetEnvironmentVariable("PORTAQOR_PRIVATE_NAMES") == "none") Assert.Skip("Declared: there is no list of private names here.");
        if (names.Sources.Count == 0) Requirement.Missing("No list of private names and no private companion folder was found. Set PORTAQOR_PRIVATE_NAMES.");

        Assert.Empty(names.Find(Repository.Root, Repo.Files(Repository.Root)));
    }

    [Fact]
    public void A_copied_file_block_identifier_or_fixture_is_found()
    {
        var code = string.Join('\n', Enumerable.Range(1, 20).Select(number => $"const value{number} = computeSomething({number}, 'copied');"));
        Write("paqvilo/src/engine.mjs", code);
        Write("paqvilo/examples/orders-fixture.json", """{ "id": "3b9f4c1e-8a2d-4e7b-9c10-5f6a7b8c9d0e" }""");
        Write("repo/samples/whole.mjs", code);
        Write("repo/src/part.mjs", "// own text\n" + string.Join('\n', code.Split('\n').Skip(5).Take(9)) + "\nconst other = 1;\n");
        Write("repo/tests/orders-fixture.json", "{}");
        Write("repo/tests/data.cs", """var id = "3b9f4c1e-8a2d-4e7b-9c10-5f6a7b8c9d0e";""");
        Write("repo/tests/placeholder.cs", """var id = "0c000000-0000-4000-8000-000000000001";""");

        var found = Copies.Find(Folder("repo"), ["samples/whole.mjs", "src/part.mjs", "tests/orders-fixture.json", "tests/data.cs", "tests/placeholder.cs"], Folder("paqvilo"));

        Assert.Contains(found, finding => finding.File == "samples/whole.mjs" && finding.What.Contains("whole file", StringComparison.Ordinal));
        Assert.Contains(found, finding => finding.File == "src/part.mjs" && finding.What.Contains("lines in a row", StringComparison.Ordinal));
        Assert.Contains(found, finding => finding.File == "tests/orders-fixture.json" && finding.What.Contains("file name", StringComparison.Ordinal));
        Assert.Contains(found, finding => finding.File == "tests/data.cs" && finding is { Line: 1 } && finding.What.Contains("identifier", StringComparison.Ordinal));
        Assert.DoesNotContain(found, finding => finding.File == "tests/placeholder.cs");
    }

    [Fact]
    public void A_private_name_of_the_companion_repository_is_found_and_not_repeated()
    {
        const string tenant = "zzsecrettenant", record = "3b9f4c1e-8a2d-4e7b-9c10-5f6a7b8c9d0e", person = "quentin@zzsecretfirm.com";
        Write("portaqor-invented-developer/notes.md", $"Site https://{tenant}.powerappsportals.com, record {record}, owner {person}, placeholder 11111111-1111-1111-1111-111111111111.");
        Write("repo/readme.md", $"Sign in at https://{tenant}.crm4.dynamics.com\nThe row is {record}.\nAsk {person}.\nThe word 11111111-1111-1111-1111-111111111111 is a placeholder.\n");

        var names = PrivateNames.Load(Folder("repo"));
        var found = names.Find(Folder("repo"), ["readme.md"]);

        Assert.Contains("the folder portaqor-invented-developer", names.Sources);
        Assert.Equal([1, 2, 3], found.Select(finding => finding.Line));
        Assert.DoesNotContain(found, finding => finding.What.Contains(tenant, StringComparison.OrdinalIgnoreCase) || finding.What.Contains(record, StringComparison.Ordinal));
    }

    /// <summary>A walk through the guides leaves a clone beside private notes. Its invented names are nobody's secret.</summary>
    [Fact]
    public void A_copy_of_this_repository_in_a_companion_folder_gives_no_names()
    {
        Write("portaqor-invented-developer/walk/portaqor/Portaqor.slnx", "<Solution />");
        Write("portaqor-invented-developer/walk/portaqor/tests/fixture.json", "https://zzinventedportal.powerappsportals.com");
        Write("portaqor-invented-developer/walk/notes.md", "Site https://zzsecrettenant.powerappsportals.com");

        Assert.Equal(["zzsecrettenant"], PrivateNames.Derive(Folder("portaqor-invented-developer")));
    }

    [Fact]
    public void Private_notes_that_somebody_is_writing_are_still_read()
    {
        Write("portaqor-invented-developer/notes.md", "Site https://zzsecrettenant.powerappsportals.com");
        Write("repo/readme.md", "Sign in at https://zzsecrettenant.crm4.dynamics.com\n");
        using var writer = new FileStream(Path.Combine(Folder("portaqor-invented-developer"), "notes.md"), FileMode.Append, FileAccess.Write, FileShare.Read);

        Assert.Single(PrivateNames.Load(Folder("repo")).Find(Folder("repo"), ["readme.md"]));
    }

    [Fact]
    public void Only_the_published_IDs_of_the_solutions_roles_may_repeat_what_private_notes_say()
    {
        const string role = "118ea55b-5771-454f-9682-987143a58de5", record = "3b9f4c1e-8a2d-4e7b-9c10-5f6a7b8c9d0e";
        Write("portaqor-invented-developer/notes.md", $"Imported role {role}. Gave it to user {record}.");
        Write("repo/deploy/dataverse-solution/Roles/Portaqor Admin.xml", $"<Role id=\"{{{role}}}\" name=\"Portaqor Admin\">\n<User id=\"{record}\" /></Role>\n");

        var found = PrivateNames.Load(Folder("repo")).Find(Folder("repo"), ["deploy/dataverse-solution/Roles/Portaqor Admin.xml"]);

        Assert.Equal(2, Assert.Single(found).Line);
    }

    [Fact]
    public void Every_shipped_dependency_and_image_has_an_allowed_licence()
    {
        var report = Licences.Check(Repository.Root, LicenceRules.Read(Repository.Root));

        Assert.Empty(report.Problems);
        Assert.Contains(report.Checked, line => line.StartsWith("src/Portaqor/Portaqor.csproj:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_licence_that_is_unknown_or_not_allowed_fails()
    {
        Git("repo");
        Write("repo/src/X/X.csproj", "<Project />");
        Write("repo/src/X/packages.lock.json", Lock("Good.Package", "Odd.Package", "Missing.Package", "Copyleft.Package", "Reviewed.Package"));
        Nuspec("Good.Package", """<license type="expression">MIT</license>""");
        Nuspec("Odd.Package", "<licenseUrl>https://example.com/terms</licenseUrl>");
        Nuspec("Copyleft.Package", """<license type="expression">GPL-3.0-only</license>""");
        Nuspec("Reviewed.Package", "<licenseUrl>https://example.com/terms</licenseUrl>");
        Write("repo/client/package-lock.json", """{ "packages": { "": {}, "node_modules/quiet": { "version": "1.0.0" }, "node_modules/tool": { "version": "1.0.0", "dev": true } } }""");
        Write("repo/deploy/Dockerfile", "ARG BASE=example.com/base\nFROM ${BASE}:1 AS build\nFROM build\n");
        Write("repo/deploy/compose.yml", "services:\n  db:\n    image: postgres:18\n");
        // A review counts for its project only.
        var rules = new LicenceRules(Allowed, [new("Reviewed.Package", "1.0.0", "src/X", "looked at"), new("Odd.Package", "1.0.0", "src/Other", "looked at")], [new("postgres", "MIT", "database")]);

        var problems = Licences.Check(Folder("repo"), rules, Folder("packages")).Problems;

        Assert.Equal(5, problems.Count);
        Assert.Contains(problems, problem => problem.Contains("Odd.Package", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("Missing.Package", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("Copyleft.Package", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("quiet", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("example.com/base:1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MIT", true)]
    [InlineData("MIT OR GPL-3.0-only", true)]
    [InlineData("(MIT OR GPL-2.0-only) AND BSD-3-Clause", true)]
    [InlineData("MIT AND GPL-3.0-only", false)]
    [InlineData("GPL-2.0-only", false)]
    [InlineData("MIT WITH Classpath-exception-2.0", false)]
    [InlineData("LicenseRef-Proprietary", false)]
    [InlineData("MIT )", false)]
    [InlineData("MIT OR", false)]
    [InlineData("", false)]
    public void A_licence_expression_needs_allowed_licences(string expression, bool accepted) => Assert.Equal(accepted, Licences.Accepts(Allowed, expression));

    [Fact]
    public void The_list_of_each_package_names_exactly_what_its_lock_file_holds()
    {
        var packages = Licences.NuGetFolder(Repository.Root);
        var projects = Sbom.PackableProjects(Repository.Root);
        Assert.Equal(["src/Portaqor.Admin/Portaqor.Admin.csproj", "src/Portaqor.Testing/Portaqor.Testing.csproj", "src/Portaqor.Tool/Portaqor.Tool.csproj", "src/Portaqor/Portaqor.csproj"], projects.Order(StringComparer.Ordinal));
        foreach (var project in projects)
        {
            using var file = JsonDocument.Parse(File.ReadAllText(Repository.PathOf(Path.GetDirectoryName(project)!, "packages.lock.json")));
            var locked = file.RootElement.GetProperty("dependencies").EnumerateObject().SelectMany(framework => framework.Value.EnumerateObject()).ToList();
            var expected = locked.Where(package => package.Value.GetProperty("type").GetString() != "Project")
                .Select(package => $"{package.Name}@{package.Value.GetProperty("resolved").GetString()}").ToList();
            // The tool starts applications, and needs no package itself.
            if (project is not ("src/Portaqor/Portaqor.csproj" or "src/Portaqor.Tool/Portaqor.Tool.csproj")) expected.Add($"Portaqor@{Sbom.Identity(Repository.Root, "src/Portaqor/Portaqor.csproj").Version}");

            var list = Sbom.ForProject(Repository.Root, project, packages);

            Assert.Equal(expected.Order(StringComparer.Ordinal), Sbom.Libraries(list, "nuget"));
            Assert.All(list["components"]!.AsArray(), component => Assert.NotNull(component!["licenses"]));
        }
        Assert.Empty(Sbom.Libraries(Sbom.ForClient(Repository.PathOf("src", "client")), "npm"));
    }

    [Fact]
    public void A_package_without_its_list_or_with_another_is_refused()
    {
        var expected = Sbom.Document(Sbom.Component("library", "Thing", "1.0.0", "pkg:nuget/Thing@1.0.0", "MIT", null),
            [Sbom.Component("library", "Needed", "2.0.0", "pkg:nuget/Needed@2.0.0", "MIT", null)]);
        var other = Sbom.Document(Sbom.Component("library", "Thing", "1.0.0", null, null, null), [Sbom.Component("library", "Else", "1.0.0", "pkg:nuget/Else@1.0.0", null, null)]);
        var without = Package("without.nupkg", null);
        var wrong = Package("wrong.nupkg", other.ToJsonString());
        var right = Package("right.nupkg", expected.ToJsonString());

        Assert.Contains(Check(without).Problems, problem => problem.Contains("no list", StringComparison.Ordinal));
        Assert.Contains(Check(wrong).Problems, problem => problem.Contains("differs from the lock file", StringComparison.Ordinal));
        Assert.Empty(Check(right).Problems);
        var incomplete = Package("incomplete.nupkg", expected.ToJsonString(), readme: null, icon: false);
        Assert.Contains(Check(incomplete).Problems, problem => problem.Contains("README.md", StringComparison.Ordinal));
        Assert.Contains(Check(incomplete).Problems, problem => problem.Contains("icon", StringComparison.Ordinal));
        Assert.Contains("no text of its licence", Assert.Single(Check(Package("unlicensed.nupkg", expected.ToJsonString(), licence: false)).Problems), StringComparison.Ordinal);

        Report Check(string path)
        {
            var report = new Report();
            Packages.CheckPackage(path, "Thing", expected, "abc123", report);
            return report;
        }
    }

    [Theory]
    [InlineData("1.2.3", "[1.2.3]", true)]
    [InlineData("1.2.3-rc.2", "[1.2.3-rc.2]", true)]
    [InlineData("1.2.3-rc.2", "1.2.3-rc.2", false)]
    [InlineData("1.2.3", "[1.2.2]", false)]
    [InlineData("1.2.3", null, false)]
    public void Admin_requires_the_exact_core_it_was_built_with(string version, string? dependency, bool matches)
    {
        var expected = Sbom.Document(Sbom.Component("library", "Portaqor.Admin", version, null, null, null), []);
        var reference = dependency is null ? "" : $"<dependency id=\"Portaqor\" version=\"{dependency}\" />";
        var package = Package("admin.nupkg", expected.ToJsonString(), id: "Portaqor.Admin", dependencies: reference);
        var report = new Report();
        Packages.CheckPackage(package, "Portaqor.Admin", expected, "abc123", report);
        if (matches) Assert.Empty(report.Problems);
        else Assert.Contains($"[{version}]", Assert.Single(report.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Dockerfile_of_deploy_is_built_and_nothing_else()
    {
        Git("repo");
        Write("repo/deploy/Dockerfile", "FROM scratch\n");
        Write("repo/deploy/Dockerfile.dockerignore", "*\n");

        Assert.Equal(["deploy/Dockerfile"], Image.Dockerfiles(Folder("repo")));
    }

    [Fact]
    public void The_image_is_compared_with_the_lock_files_and_its_list()
    {
        var content = """{ "libraries": { "Host/1.0.0": { "type": "project" }, "Portaqor/1.0.0": { "type": "project" }, "Npgsql/11.0.0": { "type": "package" }, "Smuggled/6.6.6": { "type": "package" } } }""";
        var packages = Image.ReadDependencies(content, "package").ToList();
        var locked = new HashSet<string>(["Npgsql@11.0.0"], StringComparer.OrdinalIgnoreCase);
        var own = new Dictionary<string, string> { ["Portaqor"] = "1.0.0", ["Sample.Host"] = "1.0.0" };
        var report = new Report();

        Image.Compare("image", packages, ["Npgsql@11.0.0", "Smuggled@6.6.6"], locked, own, report);

        Assert.Equal(["Npgsql", "Smuggled"], packages.Select(package => package.Name));
        Assert.Equal(2, report.Problems.Count);
        Assert.Contains(report.Problems, problem => problem.Contains("Smuggled 6.6.6 is in the image but in no lock file", StringComparison.Ordinal));
        Assert.Contains(report.Problems, problem => problem.Contains("does not name Portaqor 1.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public void An_image_without_the_licence_or_the_notices_of_a_package_is_refused()
    {
        var content = """
            { "targets": { "net11.0/linux-x64": {
                "Npgsql/11.0.0": { "runtime": { "lib/net11.0/Npgsql.dll": {} } },
                "Polly.Core/8.7.0": { "runtime": { "lib/net11.0/Polly.Core.dll": {} } },
                "Only.Names/1.0.0": { "dependencies": { "Npgsql": "11.0.0" } } } },
              "libraries": { "Npgsql/11.0.0": { "type": "package" }, "Polly.Core/8.7.0": { "type": "package" }, "Only.Names/1.0.0": { "type": "package" } } }
            """;
        var packages = Image.ReadShipped(content).ToList();
        static string Nuspec(string licence) => $"<package><metadata><license type=\"expression\">{licence}</license></metadata></package>";
        var notices = new Dictionary<string, string>
        {
            ["packages/npgsql/11.0.0/npgsql.nuspec"] = Nuspec("PostgreSQL"), ["PostgreSQL.txt"] = "text",
            ["packages/polly.core/8.7.0/polly.core.nuspec"] = Nuspec("BSD-3-Clause"),
        };

        Assert.Equal(["Npgsql", "Polly.Core"], packages.Select(package => package.Name));
        var report = Check();
        Assert.Equal(2, report.Problems.Count);
        Assert.Contains(report.Problems, problem => problem.Contains("licence of Portaqor", StringComparison.Ordinal));
        Assert.Contains(report.Problems, problem => problem.Contains("no text of the licence of Polly.Core", StringComparison.Ordinal));

        notices["LICENSE"] = "text";
        notices["packages/polly.core/8.7.0/LICENSE"] = "text";
        Assert.Empty(Check().Problems);
        notices.Remove("packages/npgsql/11.0.0/npgsql.nuspec");
        Assert.Contains(Check().Problems, problem => problem.Contains("Npgsql 11.0.0 has no entry", StringComparison.Ordinal));

        Report Check()
        {
            var report = new Report();
            Image.CheckNotices("image", packages, notices, report);
            return report;
        }
    }

    [Fact]
    public void A_released_image_names_Portaqor_and_its_version_and_claims_no_licence()
    {
        var inherited = new Dictionary<string, string>
        {
            ["org.opencontainers.image.title"] = "ubuntu", ["org.opencontainers.image.version"] = "26.04", ["org.opencontainers.image.licenses"] = "MIT",
            ["org.opencontainers.image.created"] = "2026-04-01T00:00:00+00:00",
        };
        var own = new Dictionary<string, string>
        {
            ["org.opencontainers.image.title"] = "Portaqor sample host", ["org.opencontainers.image.description"] = "Of Portaqor.", ["org.opencontainers.image.version"] = "1.2.3",
            ["org.opencontainers.image.created"] = "2026-05-02T10:00:00+02:00",
        };
        var (wrong, right) = (new Report(), new Report());

        Image.CheckLabels("image", inherited, "1.2.3", "2026-05-02T10:00:00+02:00", wrong);
        Image.CheckLabels("image", own, "1.2.3", "2026-05-02T10:00:00+02:00", right);

        Assert.Equal(5, wrong.Problems.Count);
        Assert.Empty(right.Problems);
        // The build of a release sets what the check asks for.
        var build = File.ReadAllText(Repository.PathOf("eng", "release-build.sh"));
        foreach (var label in own.Keys) Assert.Contains($"--label \"{label}=", build, StringComparison.Ordinal);
        Assert.DoesNotContain("image.licenses", build, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "projects": [ { "path": "a.csproj", "frameworks": [ { "transitivePackages": [ { "id": "Old", "resolvedVersion": "1.0.0", "vulnerabilities": [ {} ] } ] } ] } ] }""", 0)]
    [InlineData("""{ "problems": [ { "text": "The source could not be reached." } ], "projects": [ { "path": "a.csproj" } ] }""", 0)]
    [InlineData("""{ "projects": [] }""", 0)]
    [InlineData("""{ "projects": [ { "path": "a.csproj" } ] }""", 1)]
    [InlineData("MSBUILD : error", 0)]
    public void A_vulnerable_package_or_no_answer_of_NuGet_fails(string answer, int code)
    {
        var report = new Report();

        Vulnerabilities.ReadNuGet(answer, code, report);

        Assert.NotEmpty(report.Problems);
    }

    [Theory]
    [InlineData("""{ "metadata": { "vulnerabilities": { "total": 1 } } }""", false)]
    [InlineData("""{ "error": { "code": "ENOTFOUND" } }""", false)]
    [InlineData("", false)]
    [InlineData("""{ "metadata": { "vulnerabilities": { "total": 0 } } }""", true)]
    public void A_vulnerable_package_or_no_answer_of_npm_fails(string answer, bool passes)
    {
        var report = new Report();

        Vulnerabilities.ReadNpm(answer, "package-lock.json", report);

        Assert.Equal(passes, report.Problems.Count == 0);
    }

    [Fact]
    public void Nothing_that_was_not_checked_counts_as_passed_in_a_release()
    {
        var report = new Report();
        report.NotChecked.Add("a tool is missing");

        using var printed = new StringWriter();

        Assert.Equal((0, 1), (report.Print("check", strict: false, printed), report.Print("check", strict: true, printed)));
    }

    [Fact]
    public void The_repository_names_no_internal_number_and_no_removed_paper() => Assert.Empty(InternalNames.Find(Repository.Root, Repo.Files(Repository.Root)));

    [Fact]
    public async Task The_signing_waits_until_the_registry_answers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var asked = 0;
        // As Docker does while the registry in the container does not listen yet: the first connections are taken and reset.
        var serving = Task.Run(async () =>
        {
            while (asked < 4)
            {
                using var connection = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
                if (++asked < 4) { connection.LingerState = new LingerOption(true, 0); continue; }
                var stream = connection.GetStream();
                _ = await stream.ReadAsync(new byte[4096], TestContext.Current.CancellationToken);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);

        Assert.True(Image.RegistryAnswers(((IPEndPoint)listener.LocalEndpoint).Port, TimeSpan.FromSeconds(30)));
        await serving;
        listener.Stop();
        Assert.False(Image.RegistryAnswers(((IPEndPoint)listener.LocalEndpoint).Port, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void An_internal_number_and_a_removed_paper_are_found()
    {
        // The parts are joined here, so that this file itself passes the check.
        Write("repo/code.cs", "// P10 disks, a {number:D12} format and SQL state 40001 are no internal numbers.\n// R" + "99, A" + ".001, see docs/proofs" + ".md\n");

        var found = InternalNames.Find(Folder("repo"), ["code.cs"]);

        Assert.Equal([2, 2, 2], found.Select(finding => finding.Line));
    }

    [Fact]
    public void Package_copies_keep_the_commit_without_guessing_a_branch_when_a_reference_moves()
    {
        const string url = "https://github.com/example/thing.git";
        Git("repo");
        var root = Folder("repo");
        var detached = Folder("detached");
        Write("repo/source.txt", "first");
        Commit(root);
        Repo.Run("git", ["remote", "add", "origin", url], root).Success();
        Repo.Run("git", ["worktree", "add", "--detach", "-q", detached, "HEAD"], root).Success();
        var commit = Packages.CleanCommit(detached);
        Assert.NotNull(commit);

        var first = Packages.CopySource(detached, Folder("first"), "unused", commit);
        Write("repo/source.txt", "second");
        Commit(root);
        var second = Packages.CopySource(detached, Folder("second"), "unused", commit);
        var moved = Packages.CopySource(root, Folder("moved"), "unused", commit);

        Assert.Equal(commit, first.Commit);
        Assert.Equal(first, second);
        Assert.Equal(first, moved);
        foreach (var copy in new[] { Folder("first"), Folder("second"), Folder("moved") })
        {
            Assert.Equal("first", File.ReadAllText(Path.Combine(copy, "source.txt")));
            Assert.Empty(Repo.Run("git", ["branch", "--show-current"], copy).Success().Trim());
            Assert.Equal(url, Repo.Run("git", ["remote", "get-url", "origin"], copy).Success().Trim());
        }
    }

    [Fact]
    public void Packaging_keeps_new_source_even_when_the_developer_hides_untracked_files_in_status()
    {
        Git("repo");
        var root = Folder("repo");
        Write("repo/source.txt", "first");
        Commit(root);
        Repo.Run("git", ["config", "status.showUntrackedFiles", "no"], root).Success();
        Write("repo/new.txt", "new source");

        var commit = Packages.CleanCommit(root);
        Assert.Null(commit);
        Packages.CopySource(root, Folder("copy"), "https://github.com/example/thing.git", commit);

        Assert.Equal("new source", File.ReadAllText(Folder("copy/new.txt")));
    }

    [Theory]
    [InlineData("https://example:invented@github.com/example/thing.git?test=unused#part", true, "thing")]
    [InlineData("git@github.com:example/thing.git", false, "thing")]
    [InlineData("ssh://git@github.com/example/thing.git", true, "thing")]
    [InlineData("https://github.com.example.invalid/example/other.git", false, "fallback")]
    public void Package_sources_keep_only_the_public_repository_address(string remote, bool clean, string repository)
    {
        Git("repo");
        var root = Folder("repo");
        Write("repo/source.txt", "first");
        if (clean) Commit(root);
        Repo.Run("git", ["remote", "add", "origin", remote], root).Success();

        const string fallback = "https://example:invented@github.com/example/fallback.git";
        Packages.CopySource(root, Folder("copy"), fallback, Packages.CleanCommit(root));

        Assert.Equal($"https://github.com/example/{repository}.git", Repo.Run("git", ["config", "--get", "remote.origin.url"], Folder("copy")).Success().Trim());
        Assert.Equal(remote, Repo.Run("git", ["config", "--get", "remote.origin.url"], root).Success().Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Packaging_an_uncommitted_file_keeps_it_in_both_rehearsals(bool hasCommit)
    {
        Git("repo");
        var root = Folder("repo");
        if (hasCommit)
        {
            Write("repo/source.txt", "first");
            Commit(root);
        }
        Write("repo/source.txt", "uncommitted");
        var commit = Packages.CleanCommit(root);
        Assert.Null(commit);

        var first = Packages.CopySource(root, Folder("first"), "https://github.com/example/thing.git", commit);
        var second = Packages.CopySource(root, Folder("second"), "https://github.com/example/thing.git", commit);

        Assert.Equal(first, second);
        Assert.Equal("uncommitted", File.ReadAllText(Folder("first/source.txt")));
        Assert.Equal("main", Packages.ReadmeRevision(Folder("first"), commit, "1.2.3"));
    }

    [Fact]
    public void Readmes_of_untagged_packages_link_to_the_commit_of_their_source()
    {
        const string repository = "https://github.com/example/thing";
        Git("repo");
        var root = Folder("repo");
        Write("repo/source.txt", "first");
        Commit(root);
        var commit = Packages.CleanCommit(root);
        Assert.NotNull(commit);

        var revision = Packages.ReadmeRevision(root, commit, "1.2.3-rc.2.dev");
        var packed = Packages.PackedReadme("![mark](docs/images/mark.svg)", "", repository, revision);
        var client = Packages.PackedReadme("[contract](../../docs/contracts.md#errors)", "src/client", repository, revision);

        Assert.Equal($"![mark](https://raw.githubusercontent.com/example/thing/{commit}/docs/images/mark.svg)", packed);
        Assert.Equal($"[contract]({repository}/blob/{commit}/docs/contracts.md#errors)", client);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Readmes_use_a_release_tag_only_for_its_own_commit_and_version(bool annotated)
    {
        Git("repo");
        var root = Folder("repo");
        Write("repo/source.txt", "first");
        Commit(root);
        var first = Packages.CleanCommit(root);
        Assert.NotNull(first);
        string[] options = annotated ? ["-a", "-m", "release"] : [];
        Repo.Run("git", ["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "tag.gpgSign=false", "tag", .. options, "v1.2.3-rc.2"], root).Success();
        Write("repo/source.txt", "second");
        Commit(root);
        var second = Packages.CleanCommit(root);
        Assert.NotNull(second);

        Assert.Equal("v1.2.3-rc.2", Packages.ReadmeRevision(root, first, "1.2.3-rc.2"));
        Assert.Equal(first, Packages.ReadmeRevision(root, first, "1.2.3-rc.2.dev"));
        Assert.Equal(second, Packages.ReadmeRevision(root, second, "1.2.3-rc.2"));
    }

    /// <summary>NuGet.org and npmjs.com show a packed README, and nothing that its relative links lead to is beside it there.</summary>
    [Fact]
    public void A_packed_readme_links_to_the_release_tag_and_a_relative_link_fails_the_package_check()
    {
        const string readme = """
            [Tutorial](docs/guides/tutorial.md) [the part](../../docs/contracts.md#errors) [here](#calls) <https://example.com/a> [site](https://example.com/)
            ![mark](docs/images/mark.svg) <img src="docs/images/mark.svg"> [MIT](LICENSE)
            [ref]: docs/README.md
            Classic script: `<script src="...">`, and [`code`](docs/contracts.md) is a link.

            ```html
            <a href="/SignIn">Sign in</a>
            ```
            """;

        var packed = Packages.PackedReadme(readme, "", "git@github.com:example/thing.git", "v1.2.3");
        var client = Packages.PackedReadme("[contract](../../docs/contracts.md#errors)", "src/client", "https://github.com/example/thing", "v1.2.3");

        Assert.Equal("[contract](https://github.com/example/thing/blob/v1.2.3/docs/contracts.md#errors)", client);
        Assert.Contains("[Tutorial](https://github.com/example/thing/blob/v1.2.3/docs/guides/tutorial.md)", packed, StringComparison.Ordinal);
        Assert.Contains("![mark](https://raw.githubusercontent.com/example/thing/v1.2.3/docs/images/mark.svg)", packed, StringComparison.Ordinal);
        Assert.Contains("mark.svg) [MIT](https://github.com/example/thing/blob/v1.2.3/LICENSE)", packed, StringComparison.Ordinal);
        Assert.Contains("[ref]: https://github.com/example/thing/blob/v1.2.3/docs/README.md", packed, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/SignIn\">", packed, StringComparison.Ordinal);
        Assert.Contains("`<script src=\"...\">`", packed, StringComparison.Ordinal);
        Assert.Contains("[`code`](https://github.com/example/thing/blob/v1.2.3/docs/contracts.md)", packed, StringComparison.Ordinal);
        Assert.Contains("[here](#calls)", packed, StringComparison.Ordinal);
        Assert.Empty(Packages.RelativeLinks(packed));
        Assert.Equal(7, Packages.RelativeLinks(readme).Count);

        var expected = Sbom.Document(Sbom.Component("library", "Thing", "1.0.0", "pkg:nuget/Thing@1.0.0", "MIT", null), []);
        var report = new Report();
        Packages.CheckPackage(Package("dead.nupkg", expected.ToJsonString(), readme: "[Tutorial](docs/guides/tutorial.md)"), "Thing", expected, "abc123", report);
        Assert.Contains("docs/guides/tutorial.md", Assert.Single(report.Problems), StringComparison.Ordinal);
    }

    /// <summary>NuGet.org shows HTML as text, so the page of the package would begin with the source of an image.</summary>
    [Fact]
    public void A_packed_readme_has_no_html_and_html_fails_the_package_check()
    {
        const string repository = "https://github.com/example/thing";
        const string readme = """
            # <img src="docs/images/mark.svg" width="32" align="absmiddle" alt=""> Thing

            Version <!--version-->1.0.0<!--/--> is <b>new</b>, see <https://example.com/a> and `<script src="...">`.

            ```html
            <p id="message"></p>
            ```
            """;

        var packed = Packages.PackedReadme(readme, "", repository, "v1.0.0");

        Assert.StartsWith("# Thing\n", packed.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("Version 1.0.0 is new, see <https://example.com/a> and `<script src=\"...\">`.", packed, StringComparison.Ordinal);
        Assert.Contains("<p id=\"message\"></p>", packed, StringComparison.Ordinal);
        Assert.Empty(Packages.Html(packed));

        // What only looks like HTML stays, and words do not grow together.
        const string similar = "A `List<b>` is a Task<string>, not List<T>.<br>Next <img alt=\"a > b\" src=\"x\"> line\n~~~html\n```\n<b>one</b>\n~~~\n<i>two</i>";
        Assert.Equal("A `List<b>` is a Task<string>, not List<T>. Next line\n~~~html\n```\n<b>one</b>\n~~~\ntwo", Packages.PackedReadme(similar, "", repository, "v1.0.0"));

        // The files that the two registries show.
        foreach (var folder in new[] { "", "src/Portaqor.Admin", "src/Portaqor.Testing", "src/Portaqor.Tool", "src/client" })
        {
            var text = Packages.PackedReadme(File.ReadAllText(Path.Combine(Repository.Root, folder, "README.md")), folder, repository, "v1.0.0");
            Assert.Empty(Packages.Html(text));
            Assert.Matches("^# [A-Za-z]", text);
        }

        var expected = Sbom.Document(Sbom.Component("library", "Thing", "1.0.0", "pkg:nuget/Thing@1.0.0", "MIT", null), []);
        var report = new Report();
        Packages.CheckPackage(Package("html.nupkg", expected.ToJsonString(), readme: "# <img src=\"https://example.com/mark.svg\"> Thing"), "Thing", expected, "abc123", report);
        Assert.Contains("<img", Assert.Single(report.Problems), StringComparison.Ordinal);
    }

    private string Folder(string relative) => Path.Combine(_folder, relative);

    private void Write(string relative, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Folder(relative))!);
        File.WriteAllText(Folder(relative), content);
    }

    private void Git(string relative)
    {
        Directory.CreateDirectory(Folder(relative));
        Repo.Run("git", ["init", "-q"], Folder(relative)).Success();
    }

    private static void Commit(string root)
    {
        Repo.Run("git", ["add", "source.txt"], root).Success();
        Repo.Run("git", ["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-qm", "source"], root).Success();
    }

    private void Nuspec(string id, string license) =>
        Write($"packages/{id.ToLowerInvariant()}/1.0.0/{id.ToLowerInvariant()}.nuspec", $"<package><metadata><id>{id}</id>{license}</metadata></package>");

    private static string Lock(params string[] packages) =>
        $$"""{ "version": 2, "dependencies": { "net11.0": { {{string.Join(',', packages.Select(name => $"\"{name}\": {{ \"type\": \"Direct\", \"resolved\": \"1.0.0\" }}"))}} } } }""";

    private string Package(string name, string? list, bool licence = true, string? readme = "# Thing", string id = "Thing", string dependencies = "", bool icon = true)
    {
        var path = Folder(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add($"{id}.nuspec", $"""
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <license type="expression">MIT</license>
                <readme>README.md</readme>
                <icon>icon.png</icon>
                <projectUrl>https://example.org/</projectUrl>
                <description>Example project</description>
                <tags>example</tags>
                <repository type="git" url="https://github.com/example/thing" commit="abc123" />
                <dependencies><group targetFramework="net11.0">{dependencies}</group></dependencies>
              </metadata>
            </package>
            """);
        if (list is not null) Add($"{Packages.Manifest}/{id}.cdx.json", list);
        if (licence) Add("LICENSE", "text");
        if (icon) Add("icon.png", "image");
        if (readme is not null) Add("README.md", readme);
        return path;

        void Add(string entry, string content)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
            writer.Write(content);
        }
    }
}
