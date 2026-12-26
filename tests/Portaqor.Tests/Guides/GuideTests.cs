using System.Security.Cryptography;
using System.Text.RegularExpressions;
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

    private static readonly string[] Folders = ["docs", "samples", "deploy", "eng"];

    [Fact]
    public void Every_clone_of_the_simulator_allows_long_paths()
    {
        var documents = Folders.SelectMany(folder => Directory.GetFiles(Repository.PathOf(folder), "*.md", SearchOption.AllDirectories))
            .Append(Repository.PathOf("README.md")).Append(Repository.PathOf("CONTRIBUTING.md"));
        var clones = documents.SelectMany(path => File.ReadLines(path)
            .Where(line => line.Contains("git clone", StringComparison.Ordinal) && line.Contains("/paqvilo", StringComparison.Ordinal))
            .Select(line => (Document: Path.GetFileName(path), Line: line))).ToList();

        Assert.True(clones.Count >= 3, "The clone commands were not found.");
        // Without it Git on Windows cannot write the longest files of the simulator, and the checkout fails.
        Assert.All(clones, clone => Assert.True(clone.Line.Contains("core.longpaths=true", StringComparison.Ordinal), $"{clone.Document}: {clone.Line}"));
    }

    [Fact]
    public void The_guides_use_the_same_commit_of_Paqvilo_as_the_build_server()
    {
        static string Pin(string file) => Regex.Match(File.ReadAllText(file),
            @"repository: maksii/paqvilo\s+ref: (\S+)", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value;

        var commit = Pin(Repository.PathOf(".github", "actions", "setup", "action.yml"));
        Assert.Matches("^[0-9a-f]{40}$", commit);
        Assert.Equal(commit, Pin(Path.Combine(Folder, "paqvilo.md")));

        foreach (var guide in Tries)
        {
            var lines = File.ReadAllLines(Path.Combine(Folder, guide));
            var clone = Assert.Single(lines, line => line.StartsWith("git clone ", StringComparison.Ordinal) && line.Contains("/paqvilo", StringComparison.Ordinal));
            Assert.Contains("--branch 1.0.0 https://github.com/maksii/paqvilo ", clone, StringComparison.Ordinal);
            Assert.Contains($"git -C {clone.Split(' ')[^1]} checkout {commit}", lines);
        }
    }

    [Theory]
    [InlineData("installation.md")]
    [InlineData("tutorial.md")]
    [InlineData("upgrade.md")]
    public void A_build_from_source_has_a_version_of_its_own(string guide)
    {
        var text = File.ReadAllText(Path.Combine(Folder, guide));

        // NuGet keeps what it has restored once, so a second build with the same version would not be used.
        Assert.Matches(@"\d+\.\d+\.\d+\S*-dev\.g\$\(git -C \S+ rev-parse --short HEAD\)", text);
        Assert.DoesNotContain("nuget locals", text, StringComparison.Ordinal);
        Assert.All(text.Split('\n').Where(line => line.StartsWith("dotnet pack ", StringComparison.Ordinal)),
            line => Assert.Contains("-p:Version=", line, StringComparison.Ordinal));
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

        // The simulator is a separate program. What it asks for can be read where there is a copy of it.
        var paqvilo = Environment.GetEnvironmentVariable("PORTAQOR_PAQVILO");
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null && string.IsNullOrEmpty(paqvilo); folder = folder.Parent)
            if (Path.Combine(folder.FullName, ".portaqor", "paqvilo", "bin", "paqvilo.mjs") is var copy && File.Exists(copy)) paqvilo = copy;
        Assert.SkipWhen(string.IsNullOrEmpty(paqvilo), "There is no copy of Paqvilo.");
        Assert.Equal(asked, Regex.Match(File.ReadAllText(paqvilo!), @"MINIMUM_NODE = '([\d.]+)'", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value);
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
