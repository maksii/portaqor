using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.Pipeline;
using Portaqor.Release;
using Portaqor.TestKit;

namespace Portaqor.Tests.ReleaseChecks;

/// <summary>What the workflows of the build server run, and with which rights. Nothing of them runs here.</summary>
public sealed partial class WorkflowTests
{
    private static readonly string[] Files = [.. Directory.GetFiles(Repository.PathOf(".github"), "*.yml", SearchOption.AllDirectories)];

    private static string Release => File.ReadAllText(Repository.PathOf(".github", "workflows", "release.yml")).ReplaceLineEndings("\n");

    /// <summary>A tag or a branch can be moved by whoever can write to that repository; a commit cannot.</summary>
    [Fact]
    public void Every_action_and_every_other_repository_is_pinned_to_a_commit()
    {
        foreach (var file in Files)
        {
            var text = File.ReadAllText(file);
            foreach (Match action in Uses().Matches(text))
                Assert.True(action.Groups[1].Value.StartsWith("./", StringComparison.Ordinal) || Commit().IsMatch(action.Groups[1].Value.Split('@')[^1]),
                    $"{file}: {action.Groups[1].Value}");
            foreach (Match other in OtherRepository().Matches(text))
                Assert.True(Commit().IsMatch(other.Groups[1].Value), $"{file}: another repository at {other.Groups[1].Value}");
        }
    }

    [Fact]
    public void The_registry_job_promotes_only_verified_release_packages()
    {
        var publish = File.ReadAllText(Repository.PathOf(".github", "workflows", "publish.yml")).ReplaceLineEndings("\n");
        Assert.Contains("if: github.ref == 'refs/heads/main'", publish, StringComparison.Ordinal);
        Assert.Contains("environment: registries", publish, StringComparison.Ordinal);
        Assert.Contains("id-token: write", publish, StringComparison.Ordinal);
        Assert.Equal(["actions/setup-node", "NuGet/login"], Uses().Matches(publish).Select(action => action.Groups[1].Value.Split('@')[0]));
        Assert.Contains("--signer-workflow \"$repo/.github/workflows/release.yml\"", publish, StringComparison.Ordinal);
        Assert.Contains("--source-ref \"refs/tags/$TAG\" --source-digest \"$commit\"", publish, StringComparison.Ordinal);
        var verify = publish.IndexOf("gh attestation verify", StringComparison.Ordinal);
        foreach (var command in new[] { "NuGet/login@", "dotnet nuget push", "npm publish" })
            Assert.InRange(verify, 0, publish.IndexOf(command, StringComparison.Ordinal) - 1);
        var identity = publish.IndexOf(".name == \"portaqor\" and .version == $version", StringComparison.Ordinal);
        Assert.InRange(identity, verify + 1, publish.IndexOf("NuGet/login@", StringComparison.Ordinal) - 1);
        Assert.Contains("--ignore-scripts --access public", publish, StringComparison.Ordinal);
        foreach (var package in new[] { "Portaqor", "Portaqor.Admin", "Portaqor.Testing", "Portaqor.Tool" })
        {
            Assert.Contains($"\"{package}.$version.nupkg\"", publish[..verify], StringComparison.Ordinal);
            Assert.Contains($"\"{package}.$version.snupkg\"", publish[..verify], StringComparison.Ordinal);
            Assert.Contains(package, publish.Split("for id in ", StringSplitOptions.None)[1].Split(';')[0].Split(' '));
        }
        Assert.Contains("dotnet nuget push \"$id.${TAG#v}.nupkg\"", publish, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_tool_that_is_downloaded_has_a_checksum()
    {
        var downloads = File.ReadLines(Repository.PathOf("eng", "install-tools.sh")).Select(line => line.TrimStart())
            .Where(line => line.StartsWith("get https://", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(downloads);
        Assert.All(downloads, line => Assert.Matches("^get \\S+ \\S+ (sha256:[0-9a-f]{64}|sha512:[A-Za-z0-9+/]{86}==)$", line));
    }

    [Theory]
    [InlineData("Darwin-arm64", "darwin_arm64", "macOS-ARM64", "darwin-arm64", "osx-arm64")]
    [InlineData("Darwin-x86_64", "darwin_amd64", "macOS-64bit", "darwin-amd64", "osx-x64")]
    [InlineData("Linux-x86_64", "linux_amd64", "Linux-64bit", "linux-amd64", "linux-x64")]
    public void The_installer_downloads_native_tools(string platform, string syft, string trivy, string cosign, string bicep)
    {
        var script = File.ReadAllText(Repository.PathOf("eng", "install-tools.sh"));
        var branch = script.Split(platform + ")", StringSplitOptions.None);
        Assert.Equal(2, branch.Length);
        var downloads = branch[1].Split(";;", StringSplitOptions.None)[0];
        Assert.Contains($"_{syft}.tar.gz syft.tar.gz", downloads, StringComparison.Ordinal);
        Assert.Contains($"_{trivy}.tar.gz trivy.tar.gz", downloads, StringComparison.Ordinal);
        Assert.Contains($"/cosign-{cosign} cosign", downloads, StringComparison.Ordinal);
        Assert.Contains($"/bicep-{bicep} bicep", downloads, StringComparison.Ordinal);
    }

    /// <summary>
    /// The jobs that can sign as this repository run no code of it and none of another project: no checkout, only actions of GitHub and of
    /// Sigstore. What they sign was built by a job without that right.
    /// </summary>
    [Fact]
    public void The_jobs_that_sign_run_nothing_but_the_pinned_actions()
    {
        var jobs = Jobs();
        // The website is published by its own workflow, which has a test of its own below.
        var signing = jobs.Where(job => job.Value.Contains("id-token: write", StringComparison.Ordinal) && job.Key != "publish-site").ToList();

        Assert.Equal(["publish-image", "publish-release"], signing.Select(job => job.Key).Order(StringComparer.Ordinal));
        foreach (var (name, body) in signing)
        {
            foreach (Match action in Uses().Matches(body))
                Assert.Matches("^(actions/download-artifact|actions/attest|sigstore/cosign-installer)@", action.Groups[1].Value);
            foreach (var program in (string[])["check.sh", "dotnet", "npm", "node", "paqvilo"])
                Assert.DoesNotContain(program, Commands(body), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// GitHub starts no workflow for the release that the token of a workflow makes, so the release calls the website itself, and as a release:
    /// a value that was not measured fails it. Of the called workflow only the job that deploys may write, and it runs no code of the repository.
    /// </summary>
    [Fact]
    public void A_release_publishes_the_website()
    {
        var call = Jobs()["publish-site"];
        Assert.Contains("\n    needs: publish-release\n", call, StringComparison.Ordinal);
        Assert.Contains("\n    uses: ./.github/workflows/site.yml\n    with:\n      release: true\n", call, StringComparison.Ordinal);

        var site = File.ReadAllText(Repository.PathOf(".github", "workflows", "site.yml")).ReplaceLineEndings("\n");
        Assert.Contains("\n  workflow_call:\n    inputs:\n      release:\n", site, StringComparison.Ordinal);
        Assert.Contains("\n  workflow_dispatch:\n", site, StringComparison.Ordinal);
        Assert.Contains("node build.mjs ${{ inputs.release && '--release' || '' }}", site, StringComparison.Ordinal);
        var split = site.IndexOf("\n  deploy:\n", StringComparison.Ordinal);
        Assert.DoesNotContain(": write", site[..split], StringComparison.Ordinal);
        Assert.DoesNotContain("run:", site[split..], StringComparison.Ordinal);
        Assert.Equal(["actions/deploy-pages"], Uses().Matches(site[split..]).Select(action => action.Groups[1].Value.Split('@')[0]));
    }

    [Fact]
    public void Only_the_publishing_jobs_may_write_and_every_job_names_its_rights()
    {
        Assert.Contains("\npermissions: {}\n", Release, StringComparison.Ordinal);
        foreach (var (name, body) in Jobs())
        {
            Assert.Contains("\n    permissions:\n", body, StringComparison.Ordinal);
            if (!name.StartsWith("publish-", StringComparison.Ordinal)) Assert.DoesNotContain(": write", body, StringComparison.Ordinal);
        }
    }

    /// <summary>A run that was started by hand can have a tag as its ref, and publishes nothing all the same.</summary>
    [Fact]
    public void Only_the_push_of_a_tag_runs_a_job_that_may_write()
    {
        var writing = Jobs().Where(job => job.Value.Contains(": write", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(writing);
        foreach (var (name, body) in writing)
            Assert.True(body.Contains("\n    if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')\n", StringComparison.Ordinal), name);
        // The image of a released version is never pushed again, also not by a second run of the same tag.
        var image = Commands(Jobs()["publish-image"]);
        Assert.InRange(image.IndexOf("gh release view", StringComparison.Ordinal), 0, image.IndexOf("docker push", StringComparison.Ordinal) - 1);
    }

    [Fact]
    public void A_candidate_keeps_the_latest_stable_release_and_has_its_own_image()
    {
        var jobs = Jobs();
        var publish = Commands(jobs["publish-release"]);
        Assert.Contains("case $GITHUB_REF_NAME in *-*) kind=(--prerelease --latest=false);; *) kind=(--latest);; esac", publish, StringComparison.Ordinal);
        Assert.Contains("--verify-tag \"${kind[@]}\"", publish, StringComparison.Ordinal);
        Assert.Contains("artifacts/release-notes.md", Commands(jobs["build"]), StringComparison.Ordinal);
        Assert.Contains("--notes-file ../release-notes.md", publish, StringComparison.Ordinal);
        Assert.Contains("\"$IMAGE\" >> ../release-notes.md", publish, StringComparison.Ordinal);
        Assert.Contains("sha256sum -- * > ../SHA256SUMS", publish, StringComparison.Ordinal);
        Assert.Contains("cosign sign-blob --yes --bundle \"$file.sigstore.json\" \"$file\"", publish, StringComparison.Ordinal);
        var pushes = Commands(jobs["publish-image"]).Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("docker push ", StringComparison.Ordinal));
        Assert.Equal(["docker push \"$name:${GITHUB_REF_NAME#v}\""], pushes);
    }

    private static string Checks => File.ReadAllText(Repository.PathOf(".github", "workflows", "checks.yml")).ReplaceLineEndings("\n");

    [Fact]
    public void Local_release_commands_default_to_the_public_package_repository()
    {
        var client = JsonElement.Parse(File.ReadAllText(Repository.PathOf("src", "client", "package.json")));
        var url = client.GetProperty("repository").GetProperty("url").GetString()!;
        Assert.StartsWith("git+https://github.com/", url, StringComparison.Ordinal);
        Assert.EndsWith(".git", url, StringComparison.Ordinal);
        var program = File.ReadAllText(Repository.PathOf("eng", "Release", "Program.cs"));
        var image = File.ReadAllText(Repository.PathOf("eng", "release-build.sh"));
        Assert.Contains(url["git+".Length..], program, StringComparison.Ordinal);
        Assert.Contains("GITHUB_REPOSITORY:-" + url["git+https://github.com/".Length..^4], image, StringComparison.Ordinal);
    }

    [Fact]
    public void Deployment_checks_use_the_pinned_previous_release_without_a_skip_switch()
    {
        var setup = File.ReadAllText(Repository.PathOf(".github", "actions", "setup", "action.yml"));
        Assert.DoesNotContain("PORTAQOR_BASELINE=none", setup + Checks, StringComparison.Ordinal);
        Assert.Contains("baseline deploy", Checks, StringComparison.Ordinal);
        var script = File.ReadAllText(Repository.PathOf("eng", "check.sh"));
        Assert.Contains("step baseline bash eng/install-baseline.sh", script, StringComparison.Ordinal);
        var release = JsonElement.Parse(File.ReadAllText(Repository.PathOf("eng", "upgrade-baseline.json")));
        var version = release.GetProperty("version").GetString();
        Assert.Equal(ClientVersions.Previous + ".0", version);
        Assert.Matches(@"^ghcr\.io/maksii/portaqor@sha256:[0-9a-f]{64}$", release.GetProperty("image").GetString());
        Assert.Matches("^[0-9a-f]{64}$", release.GetProperty("clientSha256").GetString());
    }

    /// <summary>With "set -u" the Bash 3.2 of macOS stops at an empty array, and without axe-core this one is empty. The build server has a newer Bash.</summary>
    [Fact]
    public void The_check_of_the_website_runs_without_axe_in_the_Bash_of_macOS()
    {
        var script = File.ReadAllText(Repository.PathOf("eng", "check.sh")).ReplaceLineEndings("\n");
        var start = script.IndexOf("\nsite_browser() {", StringComparison.Ordinal);
        var function = script[start..script.IndexOf("\n}\n", start, StringComparison.Ordinal)];

        Assert.Contains("args=()", function, StringComparison.Ordinal);
        Assert.DoesNotContain("${args[@]}", function.Replace("${args[@]+\"${args[@]}\"}", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <summary>The build server runs check.sh in groups: together they are the whole of it.</summary>
    [Fact]
    public void Every_step_of_the_check_is_in_a_group_of_the_build_server()
    {
        var script = Commands(File.ReadAllText(Repository.PathOf("eng", "check.sh")).ReplaceLineEndings("\n"));
        // The long recordings run only when a developer names them.
        var steps = CheckStep().Matches(script).Select(match => match.Groups[1].Value).Where(name => !name.EndsWith("-long", StringComparison.Ordinal)).ToHashSet();
        // A test project that check.sh does not name runs under its own name, which a group must then name too.
        foreach (var project in Directory.GetFiles(Repository.PathOf("tests"), "*.csproj", SearchOption.AllDirectories))
        {
            var name = Path.GetFileNameWithoutExtension(project);
            if (name is not ("Portaqor.Tests" or "Portaqor.TestKit.Tests" or "Portaqor.IntegrationTests") && File.ReadAllText(project).Contains("Include=\"xunit.v3\"", StringComparison.Ordinal))
                steps.Add(name);
        }
        var groups = Group().Matches(Checks).Select(match => match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        string[] everywhere = ["client-build", "build", "leaks"];

        Assert.True(steps.Count > 20 && groups.Count > 1, "check.sh or the groups were not read.");
        Assert.All(groups, group => Assert.Equal(["client-build", "build", "leaks"], [group[0], group[1], group[^1]]));
        Assert.Equal(steps.Except(everywhere).Order(StringComparer.Ordinal), groups.SelectMany(group => group.Except(everywhere)).Order(StringComparer.Ordinal));

        // Keep the delayed metadata checks and Compose cluster off the live-stream stress runner.
        Assert.Single(groups, group => group.SequenceEqual(["client-build", "build", "threshold", "leaks"]));
        Assert.Single(groups, group => group.SequenceEqual(["client-build", "build", "baseline", "deploy", "leaks"]));

        // The worker stress tests and their databases need a runner to themselves.
        var workers = Assert.Single(groups, group => group.Contains("jobs"));
        Assert.Equal(["jobs"], workers.Except(everywhere));
    }

    /// <summary>One status stands for all of the checks, and a release needs the same ones.</summary>
    [Fact]
    public void The_last_job_and_the_release_need_every_check()
    {
        var checks = Checks;
        var jobs = Job().Matches(checks[checks.IndexOf("\njobs:\n", StringComparison.Ordinal)..]).Select(job => job.Groups[1].Value).ToList();

        Assert.Equal("checks", jobs[^1]);
        Assert.Contains($"\n  checks:\n    needs: [{string.Join(", ", jobs.SkipLast(1))}]\n    if: always()\n", checks, StringComparison.Ordinal);
        Assert.Contains("bash eng/check.sh ${{ inputs.release && '--release' || '' }} ${{ matrix.steps }}\n", checks, StringComparison.Ordinal);
        Assert.Contains("\n    uses: ./.github/workflows/checks.yml\n    with:\n      release: true\n", Jobs()["check"], StringComparison.Ordinal);
        Assert.Contains("\n    needs: check\n", Jobs()["build"], StringComparison.Ordinal);
    }

    /// <summary>
    /// Compose 2.38, which the build server and many computers have, fails "up --wait" for a container that has its health check disabled.
    /// </summary>
    [Fact]
    public void No_compose_file_disables_a_health_check()
    {
        var files = Repo.Files(Repository.Root).Where(file => Path.GetFileName(file).StartsWith("compose", StringComparison.Ordinal) && file.EndsWith(".yml", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.DoesNotMatch(@"disable:\s*true|test:\s*\[\s*""?NONE", File.ReadAllText(Path.Combine(Repository.Root, file))));
    }

    /// <summary>The operator fills in a copy of an example beside its template, because the template is named by a relative path.</summary>
    [Fact]
    public void The_documented_copy_of_a_parameter_file_builds_and_stays_out_of_Git()
    {
        var guide = File.ReadAllText(Repository.PathOf("deploy", "azure", "README.md"));
        var copies = new[] { "infrastructure.local.bicepparam", "app.local.bicepparam" };

        foreach (var name in copies)
        {
            Assert.Contains(name, guide, StringComparison.Ordinal);
            Assert.Equal(0, Repo.Run("git", ["check-ignore", "-q", "--no-index", $"deploy/azure/{name}"], Repository.Root).Code);
        }

        if (Tools.Find(Repository.Root, "bicep") is not { } bicep) Requirement.Missing("bicep was not found, see eng/README.md.");
        else
        {
            var copy = Repository.PathOf("deploy", "azure", $"test-{Guid.NewGuid():N}.local.bicepparam");
            File.Copy(Repository.PathOf("deploy", "azure", "example.bicepparam"), copy);
            try
            {
                Repo.Run(bicep, ["build-params", copy, "--stdout", "--no-restore"], Repository.Root).Success();
            }
            finally
            {
                File.Delete(copy);
            }
        }
    }

    private static Dictionary<string, string> Jobs()
    {
        var jobs = Release[(Release.IndexOf("\njobs:\n", StringComparison.Ordinal) + 7)..];
        var starts = Job().Matches(jobs);
        return starts.Select((start, index) => (start.Groups[1].Value, jobs[start.Index..(index + 1 < starts.Count ? starts[index + 1].Index : jobs.Length)]))
            .ToDictionary(job => job.Item1, job => job.Item2);
    }

    /// <summary>The text without its comments.</summary>
    private static string Commands(string body) => string.Join('\n', body.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    [GeneratedRegex(@"^\s*(?:-\s+)?uses:\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex Uses();

    [GeneratedRegex(@"repository:\s+\S+\s+ref:\s+(\S+)")]
    private static partial Regex OtherRepository();

    /// <summary>The name of each <c>step</c> or <c>tests</c> of check.sh, also after another command on the same line.</summary>
    [GeneratedRegex(@"(?:^|[;&({]|\bthen)\s*(?:(?:[A-Z_]+=\S+|turn;)\s+)*(?:step|tests) ([a-z][a-z-]*)\b", RegexOptions.Multiline)]
    private static partial Regex CheckStep();

    [GeneratedRegex(@"^ {12}steps: (.+)$", RegexOptions.Multiline)]
    private static partial Regex Group();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Commit();

    [GeneratedRegex(@"^  ([a-z][a-z-]*):$", RegexOptions.Multiline)]
    private static partial Regex Job();
}
