using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Portaqor.Release;

/// <summary>A place in the repository that must not be there. It names the kind, never the private value.</summary>
public sealed record Finding(string File, int Line, string What);

/// <summary>No code, data or identifier of Paqvilo is copied into the repository.</summary>
public static partial class Copies
{
    /// <summary>Lines in a row, after blank and trivial lines are left out, that two files may not share.</summary>
    public const int Block = 8;

    private static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".js", ".mjs", ".ts", ".tsx", ".css", ".html", ".sh", ".ps1", ".sql", ".liquid" };
    private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "readme.md", "license", "license.md", "package.json", "package-lock.json", "dockerfile", ".gitignore", ".gitattributes", ".editorconfig", ".dockerignore",
        "index.html", "index.ts", "index.js", "index.mjs", "tsconfig.json", "playwright.config.ts", "program.cs", "compose.yml", "docker-compose.yml",
        "contributing.md", "security.md", "changelog.md", "agents.md", "claude.md", "page.html", "packages.lock.json",
    };

    /// <summary>Identifiers that Microsoft gives to every environment, so that both have them from there: the template of the role System Administrator.</summary>
    private static readonly HashSet<string> OfMicrosoft = new(StringComparer.OrdinalIgnoreCase) { "627090ff-40a3-4053-8790-584edc5be201" };

    /// <summary>The package containing the Paqvilo CLI used by the tests, or null.</summary>
    public static string? FindPaqvilo(string root, string? program = null)
    {
        program ??= Environment.GetEnvironmentVariable("PORTAQOR_PAQVILO");
        if (!string.IsNullOrEmpty(program))
        {
            // Test runners can change the working directory to the assembly folder.
            if (!Path.IsPathRooted(program) && !File.Exists(program)) program = Path.Combine(root, program);
            return File.Exists(program) ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(program))) : null;
        }
        return Repo.Above(root).Select(folder => Path.Combine(folder, ".portaqor", "simulator", "node_modules", "paqvilo"))
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "bin", "paqvilo.mjs")));
    }

    internal static IEnumerable<string> PaqviloFiles(string paqvilo)
    {
        // The npm executable in bin is source code. Other bin folders can hold build output.
        var cli = Path.Combine(paqvilo, "bin", "paqvilo.mjs");
        return Directory.EnumerateFiles(paqvilo, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(file => file == cli || !Repo.IsBuildOutput(Path.GetRelativePath(paqvilo, file)));
    }

    /// <summary>Compares every file of the repository with every file of Paqvilo.</summary>
    public static IReadOnlyList<Finding> Find(string root, IReadOnlyList<string> files, string paqvilo)
    {
        var hashes = new HashSet<string>();
        var blocks = new HashSet<string>();
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in PaqviloFiles(paqvilo))
        {
            var bytes = File.ReadAllBytes(file);
            var text = Text(bytes);
            hashes.Add(Hash(text ?? Convert.ToBase64String(bytes)));
            names.Add(Path.GetFileName(file));
            if (text is null) continue;
            foreach (Match match in Identifier().Matches(text)) identifiers.Add(match.Value);
            if (Code.Contains(Path.GetExtension(file)))
                foreach (var (_, block) in Windows(text)) blocks.Add(block);
        }

        var findings = new List<Finding>();
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, file));
            var text = Text(bytes);
            if (bytes.Length >= 100 && hashes.Contains(Hash(text ?? Convert.ToBase64String(bytes)))) findings.Add(new(file, 0, "the whole file is also in Paqvilo"));
            var name = Path.GetFileName(file);
            // Fixtures are data. Program files of the same name, such as a plugins.mjs, say nothing; their content is compared above and below.
            if ((file.StartsWith("samples/", StringComparison.Ordinal) || file.StartsWith("tests/", StringComparison.Ordinal)) && !Code.Contains(Path.GetExtension(file)) && !CommonNames.Contains(name) && names.Contains(name))
                findings.Add(new(file, 0, "a fixture of Paqvilo has the same file name"));
            if (text is null) continue;
            var lines = text.Split('\n');
            for (var line = 0; line < lines.Length; line++)
                if (Identifier().Matches(lines[line]).Any(match => !Trivial(match.Value) && !OfMicrosoft.Contains(match.Value) && identifiers.Contains(match.Value)))
                    findings.Add(new(file, line + 1, "an identifier that Paqvilo also has"));
            if (!Code.Contains(Path.GetExtension(file))) continue;
            var last = -Block;
            foreach (var (line, block) in Windows(text))
                if (blocks.Contains(block) && line - last >= Block) findings.Add(new(file, last = line, $"{Block} lines in a row are also in Paqvilo"));
        }
        return findings;
    }

    private static IEnumerable<(int Line, string Block)> Windows(string text)
    {
        var lines = text.Split('\n').Select((line, index) => (Number: index + 1, Text: line.Trim()))
            .Where(line => line.Text.Length >= 8 && !Plain().IsMatch(line.Text)).ToList();
        for (var start = 0; start + Block <= lines.Count; start++)
            yield return (lines[start].Number, string.Join('\n', lines.Skip(start).Take(Block).Select(line => line.Text)));
    }

    /// <summary>
    /// Identifiers that are nobody's data: numbered placeholders such as 0c000000-0000-4000-8000-000000000001 or
    /// 11111111-2222-4333-8444-555555555555, and identifiers of versions 3 and 5, which are hashes of names.
    /// </summary>
    public static bool Trivial(string identifier) =>
        identifier.Count(character => character == '0') >= 18
        || identifier[14] is '3' or '5'
        || identifier.Split('-').Select((group, index) => index is 2 or 3 ? group[1..] : group).All(group => group.Distinct().Count() == 1);

    private static string? Text(byte[] bytes) =>
        Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 4096)) >= 0 ? null : Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex Identifier();

    // Lines that say nothing about where code comes from: braces, imports, usings, namespaces and closing calls.
    [GeneratedRegex(@"^(using |import |export \* |namespace |</?\w+>$|[\W_]+$)")]
    private static partial Regex Plain();
}

/// <summary>
/// Names that must never be in the public repository: from a list outside the repository, and from the private companion
/// repositories when they are beside it. Nothing is copied from them, and no finding repeats a name.
/// </summary>
/// <param name="Listed">Names of the list, searched as written, also with spaces.</param>
/// <param name="Derived">Names of tenants and sites, identifiers and addresses, searched as whole words.</param>
/// <param name="Sources">Where they came from. None means that nothing could be checked.</param>
public sealed partial record PrivateNames(IReadOnlySet<string> Listed, IReadOnlySet<string> Derived, IReadOnlyList<string> Sources)
{
    private static readonly HashSet<string> PublicLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "example", "contoso", "fabrikam", "yourorg", "your-org", "yoursite", "your-site", "organization", "portaqor", "paqvilo", "mirage", "localhost", "login", "learn",
    };

    /// <summary>Reads the list and the companion repositories that are beside the repository or above it.</summary>
    public static PrivateNames Load(string root)
    {
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var derived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        var list = Environment.GetEnvironmentVariable("PORTAQOR_PRIVATE_NAMES") is { Length: > 0 } given ? given
            : Repo.Above(root).Select(folder => Path.Combine(folder, ".portaqor", "private-names.txt")).FirstOrDefault(File.Exists);
        if (list is not null && File.Exists(list))
        {
            listed.UnionWith(File.ReadLines(list).Select(line => line.Trim()).Where(line => line.Length > 3 && line[0] != '#'));
            if (listed.Count > 0) sources.Add("the list of private names");
        }
        // A companion is any folder "*-developer" there. Those of this project are read in whole. Others can hold gigabytes of captures, so only
        // their notes are read.
        var everything = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var folder in Repo.Above(root).Where(Directory.Exists).SelectMany(parent => Directory.EnumerateDirectories(parent, "*-developer", everything)))
        {
            var companion = Path.GetFileName(folder);
            derived.UnionWith(Derive(folder, companion.StartsWith("portaqor", StringComparison.OrdinalIgnoreCase) ? Texts() : Notes()));
            sources.Add($"the folder {companion}");
        }
        // The public Paqvilo package contains common words and identifiers that Microsoft gives to everybody.
        if (derived.Count > 0 && Copies.FindPaqvilo(root) is { } paqvilo) derived.ExceptWith(Words(paqvilo));
        // The roles of the solution keep their published IDs wherever it is imported, so notes about a real environment repeat them.
        derived.ExceptWith(RoleIds(root));
        return new(listed, derived, sources);
    }

    /// <summary>The IDs of the roles in the Dataverse solution of this repository.</summary>
    public static IEnumerable<string> RoleIds(string root)
    {
        var roles = Path.Combine(root, "deploy", "dataverse-solution", "Roles");
        return !Directory.Exists(roles) ? [] : Directory.EnumerateFiles(roles, "*.xml")
            .Select(file => System.Xml.Linq.XDocument.Load(file).Root?.Attribute("id")?.Value.Trim('{', '}')).OfType<string>();
    }

    // Somebody may be writing the notes of a companion folder right now.
    private static string ReadShared(string file)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }

    /// <summary>Names of tenants, sites and organizations, identifiers and addresses of people in the files of a folder.</summary>
    public static IReadOnlySet<string> Derive(string folder, Regex? files = null)
    {
        files ??= Texts();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var current))
        {
            foreach (var child in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(child);
                // Browser profiles and packages hold other people's names, and gigabytes of them. A copy of this repository, which a walk through
                // the guides leaves behind, holds its own invented names, which are nobody's secret.
                if (name is not ("node_modules" or ".git" or "bin" or "obj" or "User Data") && !name.Contains("profile", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(Path.Combine(child, "Portaqor.slnx"))) pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (!files.IsMatch(file) || new FileInfo(file).Length > 2_000_000) continue;
                var text = ReadShared(file);
                foreach (Match match in Host().Matches(text))
                    if (!PublicLabels.Contains(match.Groups[1].Value)) names.Add(match.Groups[1].Value);
                foreach (Match match in Identifier().Matches(text))
                    if (!Copies.Trivial(match.Value)) names.Add(match.Value);
                foreach (Match match in Address().Matches(text))
                    if (!PublicAddress().IsMatch(match.Value)) names.Add(match.Value);
            }
        }
        return names;
    }

    private static HashSet<string> Words(string paqvilo)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Copies.PaqviloFiles(paqvilo))
        {
            if (!Texts().IsMatch(file)) continue;
            var text = ReadShared(file);
            foreach (var pattern in new[] { Word(), Identifier(), Address() })
                foreach (Match match in pattern.Matches(text)) words.Add(match.Value);
        }
        return words;
    }

    /// <summary>Every line of the repository files that holds one of the names.</summary>
    public IReadOnlyList<Finding> Find(string root, IReadOnlyList<string> files)
    {
        var listed = Listed.Count == 0 ? null
            : new Regex(@"(?<![A-Za-z0-9])(?:" + string.Join('|', Listed.Select(Regex.Escape)) + @")(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));
        bool Holds(string text) =>
            listed?.IsMatch(text) == true
            || Word().Matches(text).Any(match => Derived.Contains(match.Value))
            || Identifier().Matches(text).Any(match => Derived.Contains(match.Value))
            || Address().Matches(text).Any(match => Derived.Contains(match.Value));
        var findings = new List<Finding>();
        foreach (var file in files)
        {
            if (Holds(file)) findings.Add(new(file, 0, "a private name in the path"));
            var line = 0;
            foreach (var text in File.ReadLines(Path.Combine(root, file)))
            {
                line++;
                if (Holds(text)) findings.Add(new(file, line, "a private name"));
            }
        }
        return findings;
    }

    [GeneratedRegex(@"\.(md|txt|json|mjs|js|ts|ps1|sh|cs|yml|yaml|xml|csv|http|env|html)$", RegexOptions.IgnoreCase)]
    private static partial Regex Texts();

    [GeneratedRegex(@"\.(md|yml|yaml|env)$", RegexOptions.IgnoreCase)]
    private static partial Regex Notes();

    [GeneratedRegex(@"(?<![A-Za-z0-9-])([a-z0-9][a-z0-9-]{3,})\.(?:powerappsportals\.com|powerpagessites\.com|crm\d*\.dynamics\.com|onmicrosoft\.com|sharepoint\.com|azurewebsites\.net|postgres\.database\.azure\.com|vault\.azure\.net|blob\.core\.windows\.net|azurecr\.io|azurecontainerapps\.io|trycloudflare\.com)", RegexOptions.IgnoreCase)]
    private static partial Regex Host();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+")]
    private static partial Regex Address();

    [GeneratedRegex(@"[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*")]
    private static partial Regex Word();

    [GeneratedRegex(@"@odata\.|@(example\.|contoso\.|fabrikam\.|.*\.invalid$|.*\.test$|.*\.example$|users\.noreply\.|anthropic\.|microsoft\.)|^(noreply|git)@", RegexOptions.IgnoreCase)]
    private static partial Regex PublicAddress();
}

/// <summary>Numbers of internal lists and the names of internal papers, which a reader of the repository cannot open.</summary>
public static partial class InternalNames
{
    /// <summary>Every line that names one. Lock files hold hashes, which can look like anything.</summary>
    public static IReadOnlyList<Finding> Find(string root, IReadOnlyList<string> files) =>
    [
        .. from file in files
           where !file.EndsWith("lock.json", StringComparison.Ordinal)
           let text = File.ReadAllText(Path.Combine(root, file))
           where !text.Contains('\0', StringComparison.Ordinal)
           from line in text.Split('\n').Select((content, index) => (Content: content, Number: index + 1))
           from match in Name().Matches(line.Content)
           select new Finding(file, line.Number, $"{match.Value} names an internal list or paper"),
    ];

    [GeneratedRegex(@"(?<![\w./:""-])(?:R\d{2,3}|D\d{2}|M\d\.\d\d[a-z]?|A\.\d{3}[a-z]?|PT\.\d\d[a-z]?|TM\.\d\d[a-z]?)(?![\w-])"
        + @"|(?<![\w-])(?:acceptance|brief|decisions|implementation-plan|plan-review|prior-art|proofs|project|security-rules|threat-model)\.md\b")]
    private static partial Regex Name();
}

/// <summary>The searches over every file that Git would keep.</summary>
public static class PrivateCheck
{
    /// <summary>Searches the repository. Without Paqvilo or without names the report says so.</summary>
    public static Report Check(string root)
    {
        var report = new Report();
        var files = Repo.Files(root);
        Add(InternalNames.Find(root, files), report);
        report.Checked.Add($"{files.Count} files searched for internal numbers and papers");
        if (Copies.FindPaqvilo(root) is { } paqvilo)
        {
            Add(Copies.Find(root, files, paqvilo), report);
            report.Checked.Add($"{files.Count} files compared with Paqvilo");
        }
        else report.NotChecked.Add("Paqvilo was not found, so nothing was compared with it. docs/guides/paqvilo.md says how to get it.");
        var names = PrivateNames.Load(root);
        if (names.Sources.Count > 0)
        {
            Add(names.Find(root, files), report);
            report.Checked.Add($"{files.Count} files searched for {names.Listed.Count + names.Derived.Count} private names from {string.Join(" and ", names.Sources)}");
        }
        // The build server gets no list. It says so with "none", and the maintainer runs this check with the list before a release.
        else if (Environment.GetEnvironmentVariable("PORTAQOR_PRIVATE_NAMES") == "none") report.Checked.Add("Declared: there is no list of private names here");
        else report.NotChecked.Add("No list of private names and no private companion folder was found. Set PORTAQOR_PRIVATE_NAMES to a file with one name in each line.");
        return report;
    }

    private static void Add(IReadOnlyList<Finding> findings, Report report) =>
        report.Problems.AddRange(findings.Select(finding => $"{finding.File}{(finding.Line > 0 ? ":" + finding.Line : "")}: {finding.What}"));
}
