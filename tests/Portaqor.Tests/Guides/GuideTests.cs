using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Portaqor.Release;
using Portaqor.Sigil;
using Portaqor.TestKit;

namespace Portaqor.Tests.Guides;

/// <summary>The guides exist, their commands fit the code, and every link of them leads somewhere.</summary>
public sealed partial class GuideTests
{
    private static readonly string Folder = Repository.PathOf("docs", "guides");

    /// <summary>The documents that try Portaqor against the simulator on the own computer. Every other command is for a server.</summary>
    private static readonly string[] Tries = ["tutorial.md", "try.md", "paqvilo.md"];

    [Fact]
    public void No_step_for_a_server_starts_the_service_in_Development()
    {
        var documents = Directory.GetFiles(Folder, "*.md").Where(path => !Tries.Contains(Path.GetFileName(path)))
            .Concat(Directory.GetFiles(Repository.PathOf("deploy"), "README.md", SearchOption.AllDirectories))
            .ToList();
        // "dotnet run" reads the launch profile of the project, which says Development, and it serves what was not published.
        var found = documents.SelectMany(path => Fence().Matches(File.ReadAllText(path))
            .Where(block => Regex.IsMatch(block.Value, @"dotnet run\b|ENVIRONMENT=Development|--environment[ =]Development", RegexOptions.None, TimeSpan.FromSeconds(5)))
            .Select(block => $"{Path.GetFileName(path)}: {block.Value}"));

        Assert.Empty(found);
        var installation = File.ReadAllText(Path.Combine(Folder, "installation.md"));
        var start = installation.Split("\n## 9. ")[1].Split("\n## 10. ")[0];
        Assert.Contains("dotnet publish", start, StringComparison.Ordinal);
        Assert.Contains("dotnet ServiceDesk.dll check", start, StringComparison.Ordinal);
    }

    [Fact]
    public void No_guide_requires_a_checkout_or_build_of_Paqvilo()
    {
        var documents = Repo.Files(Repository.Root).Where(path => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Append(".github/actions/setup/action.yml");
        var obsolete = new Regex(@"(?:\bgit (?:clone|-C) |\bdocker build|repository: ).*paqvilo|\.portaqor/paqvilo|pq-paqvilo:",
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));
        Assert.Empty(documents.SelectMany(path => File.ReadLines(Repository.PathOf(path))
            .Where(line => obsolete.IsMatch(line)).Select(line => $"{path}: {line}")));

        var sample = File.ReadAllLines(Path.Combine(Folder, "try.md"));
        Assert.Contains("docker compose -f deploy/compose.yml up -d --wait", sample);
        Assert.DoesNotContain(sample, line => line.Contains("install-paqvilo", StringComparison.Ordinal));
    }

    [Fact]
    public void The_guides_use_the_locked_release_of_Paqvilo()
    {
        static JsonNode Read(string file) => JsonNode.Parse(File.ReadAllText(Repository.PathOf("eng", "paqvilo", file)))!;
        var version = Read("package.json")["devDependencies"]!["paqvilo"]!.GetValue<string>();
        var packages = Read("package-lock.json")["packages"]!;
        var locked = packages["node_modules/paqvilo"]!;
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
        Assert.Equal(version, packages[""]!["devDependencies"]!["paqvilo"]!.GetValue<string>());
        Assert.True(locked["dev"]!.GetValue<bool>());
        Assert.Equal("bin/paqvilo.mjs", locked["bin"]!["paqvilo"]!.GetValue<string>());
        Assert.Equal(version, locked["version"]!.GetValue<string>());
        Assert.Equal($"https://registry.npmjs.org/paqvilo/-/paqvilo-{version}.tgz", locked["resolved"]!.GetValue<string>());
        Assert.Matches(@"^sha512-[A-Za-z0-9+/]{86}==$", locked["integrity"]!.GetValue<string>());
        Assert.Contains($"paqvilo@{version}", File.ReadAllText(Path.Combine(Folder, "paqvilo.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_examples_start_the_installed_CLI_from_their_working_directories()
    {
        const string cli = ".portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs";
        const string start = $"node samples/environment/mirage/start.mjs --paqvilo {cli}";
        var tutorial = File.ReadAllLines(Path.Combine(Folder, "tutorial.md"));
        Assert.Contains(start, tutorial);
        Assert.Contains($"{start} --page ../workshop/page.html", tutorial);

        var guide = File.ReadAllLines(Path.Combine(Folder, "paqvilo.md"));
        Assert.Contains($"node mirage/start.mjs --paqvilo ../../{cli}", guide);
        Assert.Contains($"export SAMPLE_PAQVILO=\"$PWD/{cli}\"", guide);
        var ciStart = Assert.Single(guide, line => line.TrimStart().StartsWith($"{start} ", StringComparison.Ordinal));
        // Mirage reads the client once at startup. A fresh checkout has no dist folder.
        Assert.Contains("- run: cd src/client && npm ci --ignore-scripts && npm run build", guide.TakeWhile(line => line != ciStart));
    }

    [Theory]
    [InlineData("installation.md")]
    [InlineData("tutorial.md")]
    [InlineData("upgrade.md")]
    public void A_build_from_source_has_a_version_of_its_own(string guide)
    {
        var text = File.ReadAllText(Path.Combine(Folder, guide));

        // NuGet keeps what it has restored once, so a second build with the same version would not be used.
        // A stable version starts a suffix with -dev. A candidate keeps its numeric identifier before .dev.
        Assert.Matches(@"(?:version|VERSION)=\d+\.\d+\.\d+-(?:[A-Za-z]+\.\d+\.)?dev\.g\$\(git -C \S+ rev-parse --short HEAD\)", text);
        Assert.DoesNotContain("nuget locals", text, StringComparison.Ordinal);
        var commands = text.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.StartsWith("dotnet pack ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(commands);
        Assert.All(commands, line => Assert.Contains("-p:Version=", line, StringComparison.Ordinal));
        Assert.DoesNotMatch(@"dotnet add package Portaqor\S* --version \d", text);
    }

    [Fact]
    public void The_guides_ask_for_the_Node_js_that_the_simulator_runs_on()
    {
        static string Asked(params string[] file) =>
            Regex.Match(File.ReadAllText(Repository.PathOf(file)), @"Node\.js(?:\]\([^)]*\))? (\d+\.\d+\.\d+) or later in the \d+\.x line", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value;

        var asked = Asked("docs", "guides", "tutorial.md");
        Assert.NotEmpty(asked);
        Assert.Equal(asked, Asked("docs", "guides", "paqvilo.md"));
        Assert.Equal(asked, Asked("CONTRIBUTING.md"));
        Assert.Equal(asked, Asked("eng", "README.md"));

        var folder = Copies.FindPaqvilo(Repository.Root);
        if (folder is null) Requirement.Missing("Install Paqvilo with bash eng/install-paqvilo.sh.");
        var cli = File.ReadAllText(Path.Combine(folder, "bin", "paqvilo.mjs"));
        Assert.Equal(asked, Regex.Match(cli, @"MINIMUM_NODE = '([\d.]+)'", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value);
    }

    [Fact]
    public void The_guides_of_the_release_exist_and_the_index_names_each_guide()
    {
        string[] required = ["installation", "certificate-replacement", "permissions", "operations", "backup-and-restore", "cost"];
        Assert.All(required, name => Assert.True(File.Exists(Path.Combine(Folder, $"{name}.md")), name));
        Assert.True(File.Exists(Repository.PathOf("SECURITY.md")), "SECURITY.md");

        var index = File.ReadAllText(Path.Combine(Folder, "README.md"));
        Assert.All(Directory.EnumerateFiles(Folder, "*.md").Select(Path.GetFileName).Where(name => name != "README.md"),
            name => Assert.Contains($"]({name})", index, StringComparison.Ordinal));
    }

    [Fact]
    public void The_private_key_of_a_portal_is_refused()
    {
        using var key = RSA.Create(2048);

        var refused = Assert.Throws<FormatException>(() => PublicKeyFile.Read(key.ExportPkcs8PrivateKeyPem()));

        Assert.Contains("private key", refused.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string> Documents() =>
        [.. Directory.EnumerateFiles(Folder, "*.md").Select(file => $"docs/guides/{Path.GetFileName(file)}").Append("deploy/power-automate/README.md").Append("SECURITY.md").Append("CHANGELOG.md").Append("CONTRIBUTING.md")];

    [Theory]
    [MemberData(nameof(Documents))]
    public void Every_link_of_a_document_leads_to_a_file_and_a_heading_of_the_repository(string document)
    {
        var file = Repository.PathOf(document.Split('/'));
        var broken = new List<string>();
        var links = Link().Matches(Fence().Replace(File.ReadAllText(file), ""));
        Assert.NotEmpty(links);
        foreach (Match link in links)
        {
            var target = link.Groups["target"].Value;
            if (target.StartsWith("https://", StringComparison.Ordinal)) continue;
            var (path, anchor) = target.Split('#', 2) is [var before, var after] ? (before, after) : (target, null);
            var found = path.Length == 0 ? file : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, path));
            if (!File.Exists(found) && !Directory.Exists(found)) broken.Add(target);
            else if (anchor is not null && !Anchors(found).Contains(anchor)) broken.Add(target);
        }

        Assert.Empty(broken);
    }

    /// <summary>The anchors that GitHub makes for the headings of a Markdown file.</summary>
    private static HashSet<string> Anchors(string file)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match heading in Heading().Matches(Fence().Replace(File.ReadAllText(file), "")))
        {
            var text = Link().Replace(heading.Groups["text"].Value.TrimEnd(), "${text}");
            var anchor = Punctuation().Replace(text.ToLowerInvariant(), "").Replace(' ', '-');
            var numbered = anchor;
            for (var number = 1; !anchors.Add(numbered); number++) numbered = $"{anchor}-{number}";
        }

        return anchors;
    }

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\((?<target>[^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"^ *```.*?^ *```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^#{1,6} (?<text>.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"[^\p{L}\p{N} _-]")]
    private static partial Regex Punctuation();
}
