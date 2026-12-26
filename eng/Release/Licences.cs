using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Portaqor.Release;

/// <summary>What is allowed, from <c>eng/licences.json</c>.</summary>
public sealed record LicenceRules(IReadOnlyList<string> Allowed, IReadOnlyList<ReviewedPackage> Reviewed, IReadOnlyList<ReviewedImage> Images)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    /// <summary>Reads the file.</summary>
    public static LicenceRules Read(string root) => JsonSerializer.Deserialize<LicenceRules>(File.ReadAllText(Path.Combine(root, "eng", "licences.json")), Options)!;
}

/// <summary>A package that was looked at by a person, for one project and one version only.</summary>
public sealed record ReviewedPackage(string Package, string Version, string Project, string Reason);

/// <summary>A container image that is built on or run. A tool is only used to develop and test.</summary>
public sealed record ReviewedImage(string Image, string Licence, string Note, bool Tool = false);

/// <summary>Checks the licence of every dependency that is shipped or run: NuGet, npm and container images. Unknown fails.</summary>
public static partial class Licences
{
    /// <summary>Checks the repository below <paramref name="root"/>.</summary>
    public static Report Check(string root, LicenceRules rules, string? packages = null)
    {
        var report = new Report();
        packages ??= NuGetFolder(root);
        foreach (var project in ShippedProjects(root)) CheckProject(root, project, rules, packages, report);
        foreach (var file in Repo.Files(root).Where(file => Path.GetFileName(file) == "package-lock.json" && !file.StartsWith("tests/", StringComparison.Ordinal)))
            CheckNpm(root, file, rules, report);
        CheckImages(root, rules, report);
        return report;
    }

    /// <summary>Every project that is not a test and not a tool of the build.</summary>
    public static IReadOnlyList<string> ShippedProjects(string root) =>
        [.. Repo.Files(root).Where(file => file.EndsWith(".csproj", StringComparison.Ordinal) && !file.StartsWith("tests/", StringComparison.Ordinal) && !file.StartsWith("eng/", StringComparison.Ordinal))];

    /// <summary>Where NuGet keeps the packages that the projects were restored from.</summary>
    public static string NuGetFolder(string root) =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } folder ? folder
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private static void CheckProject(string root, string project, LicenceRules rules, string packages, Report report)
    {
        var folder = Path.GetDirectoryName(project)!.Replace('\\', '/');
        var lockFile = Path.Combine(root, folder, "packages.lock.json");
        if (!File.Exists(lockFile))
        {
            report.Problems.Add($"{project} has no packages.lock.json, so its dependencies are unknown.");
            return;
        }
        var count = 0;
        foreach (var package in LockFile.Read(lockFile))
        {
            count++;
            var licence = NuGetLicence(packages, package.Name, package.Version);
            if (licence is not null && Accepts(rules.Allowed, licence)) continue;
            if (rules.Reviewed.Any(entry => entry.Package.Equals(package.Name, StringComparison.OrdinalIgnoreCase) && entry.Version == package.Version && entry.Project == folder)) continue;
            report.Problems.Add($"{project}: {package.Name} {package.Version} has {(licence is null ? "no licence expression" : $"the licence '{licence}'")}, which is not allowed. eng/licences.json lists the reviewed ones.");
        }
        report.Checked.Add($"{project}: {count} packages");
    }

    /// <summary>The licence expression of a restored package, or null when the package has none or is not there.</summary>
    public static string? NuGetLicence(string packages, string name, string version)
    {
        var id = name.ToLowerInvariant();
        var nuspec = Path.Combine(packages, id, version.ToLowerInvariant(), id + ".nuspec");
        if (!File.Exists(nuspec)) return null;
        var license = XDocument.Load(nuspec).Descendants().FirstOrDefault(element => element.Name.LocalName == "license");
        return (string?)license?.Attribute("type") == "expression" ? license.Value.Trim() : null;
    }

    private static void CheckNpm(string root, string file, LicenceRules rules, Report report)
    {
        using var content = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, file)));
        var shipped = 0;
        foreach (var package in content.RootElement.GetProperty("packages").EnumerateObject())
        {
            if (package.Name.Length == 0 || (package.Value.TryGetProperty("dev", out var dev) && dev.GetBoolean())) continue;
            shipped++;
            var licence = package.Value.TryGetProperty("license", out var value) ? value.GetString() : null;
            if (licence is null || !Accepts(rules.Allowed, licence)) report.Problems.Add($"{file}: {package.Name} has the licence '{licence ?? "unknown"}', which is not allowed.");
        }
        report.Checked.Add($"{file}: {shipped} runtime packages");
    }

    private static void CheckImages(string root, LicenceRules rules, Report report)
    {
        foreach (var (file, image) in Images(root))
        {
            var entry = rules.Images.FirstOrDefault(known => known.Image == Repository(image));
            if (entry is null || (!entry.Tool && !Accepts(rules.Allowed, entry.Licence)))
                report.Problems.Add($"{file}: the image '{image}' is not listed in eng/licences.json with an allowed licence.");
        }
        report.Checked.Add($"container images: {Images(root).Select(found => found.Image).Distinct().Count()}");
    }

    /// <summary>Images that Dockerfiles start from, and images that the Compose files of <c>deploy/</c> run.</summary>
    public static IEnumerable<(string File, string Image)> Images(string root)
    {
        foreach (var file in Repo.Files(root).Where(file => !file.StartsWith("tests/", StringComparison.Ordinal)))
        {
            var name = Path.GetFileName(file);
            var dockerfile = IsDockerfile(file);
            var compose = file.StartsWith("deploy/", StringComparison.Ordinal) && name.StartsWith("compose", StringComparison.Ordinal);
            if (!dockerfile && !compose) continue;
            var text = File.ReadAllText(Path.Combine(root, file));
            var values = Arguments().Matches(text).ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value.Trim('"'));
            var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "scratch" };
            foreach (Match match in (dockerfile ? From() : ComposeImage()).Matches(text))
            {
                var image = Variable().Replace(match.Groups[1].Value.Trim('"', '\''), use =>
                    values.GetValueOrDefault(use.Groups[1].Value) ?? (use.Groups[2].Success ? use.Groups[2].Value : use.Value));
                if (!stages.Contains(image)) yield return (file, image);
                if (match.Groups.Count > 2 && match.Groups[2].Success) stages.Add(match.Groups[2].Value);
            }
        }
    }

    /// <summary>A Dockerfile, not the list of what it may see, which carries its name.</summary>
    public static bool IsDockerfile(string file) =>
        Path.GetFileName(file).Contains("Dockerfile", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".dockerignore", StringComparison.OrdinalIgnoreCase);

    /// <summary>The image name without tag and digest.</summary>
    public static string Repository(string image)
    {
        var name = image.Split('@')[0];
        var colon = name.LastIndexOf(':');
        return colon > name.LastIndexOf('/') ? name[..colon] : name;
    }

    /// <summary>True when the SPDX expression is satisfied by allowed licences: one side of OR, both sides of AND.</summary>
    public static bool Accepts(IReadOnlyList<string> allowed, string expression)
    {
        var tokens = new Queue<string>(Tokens().Matches(expression).Select(match => match.Value));
        var result = Or();
        return result == true && tokens.Count == 0;

        bool? Or()
        {
            var value = And();
            while (tokens.TryPeek(out var next) && next == "OR")
            {
                tokens.Dequeue();
                var other = And();
                value = value is null || other is null ? null : value.Value || other.Value;
            }
            return value;
        }

        bool? And()
        {
            var value = Atom();
            while (tokens.TryPeek(out var next) && next == "AND")
            {
                tokens.Dequeue();
                var other = Atom();
                value = value is null || other is null ? null : value.Value && other.Value;
            }
            return value;
        }

        bool? Atom()
        {
            if (!tokens.TryDequeue(out var token)) return null;
            if (token == "(")
            {
                var inner = Or();
                return tokens.TryDequeue(out var close) && close == ")" ? inner : null;
            }
            if (token is ")" or "AND" or "OR" or "WITH") return null;
            // An exception changes what the licence says, so a person must look at it.
            if (tokens.TryPeek(out var next) && next == "WITH") return null;
            return allowed.Contains(token, StringComparer.Ordinal);
        }
    }

    [GeneratedRegex(@"\(|\)|[^\s()]+")]
    private static partial Regex Tokens();

    [GeneratedRegex(@"^\s*FROM\s+(?:--\S+\s+)*(\S+)(?:\s+AS\s+(\S+))?", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex From();

    [GeneratedRegex(@"^\s*image:\s*([^\s#]+)", RegexOptions.Multiline)]
    private static partial Regex ComposeImage();

    [GeneratedRegex(@"^\s*ARG\s+(\w+)=(\S+)", RegexOptions.Multiline)]
    private static partial Regex Arguments();

    [GeneratedRegex(@"\$\{(\w+)(?::?-([^}]*))?\}|\$(\w+)")]
    private static partial Regex Variable();
}
