using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Portaqor.Release;

/// <summary>
/// Software bills of materials in CycloneDX 1.6, made from the lock files. They hold no time and no random number, so that two builds of
/// one source give the same file.
/// </summary>
public static class Sbom
{
    /// <summary>The list of a packable project, such as <c>src/Portaqor/Portaqor.csproj</c>.</summary>
    public static JsonObject ForProject(string root, string project, string packages)
    {
        var (name, version) = Identity(root, project);
        var folder = Path.GetDirectoryName(Path.Combine(root, project))!;
        var components = LockFile.Read(Path.Combine(folder, "packages.lock.json"))
            .Select(package => Component("library", package.Name, package.Version, $"pkg:nuget/{package.Name}@{package.Version}", Licences.NuGetLicence(packages, package.Name, package.Version), package.Sha512))
            .ToList();
        var file = XDocument.Load(Path.Combine(root, project));
        // Portaqor.Admin depends on the package Portaqor, which its lock file names as a project.
        foreach (var reference in file.Descendants("ProjectReference").Select(element => (string)element.Attribute("Include")!))
        {
            var other = Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(folder, reference))).Replace('\\', '/');
            var (otherName, otherVersion) = Identity(root, other);
            components.Add(Component("library", otherName, otherVersion, $"pkg:nuget/{otherName}@{otherVersion}", "MIT", null));
        }
        components.AddRange(file.Descendants("FrameworkReference").Select(element =>
            Component("framework", (string)element.Attribute("Include")!, "net11.0", null, "MIT", null)));
        return Document(Component("library", name, version, $"pkg:nuget/{name}@{version}", "MIT", null), components);
    }

    /// <summary>The list of the browser client: its runtime packages, of which there are none.</summary>
    public static JsonObject ForClient(string clientFolder)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(clientFolder, "package.json")));
        var name = manifest.RootElement.GetProperty("name").GetString()!;
        var version = manifest.RootElement.GetProperty("version").GetString()!;
        using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(clientFolder, "package-lock.json")));
        var components = locked.RootElement.GetProperty("packages").EnumerateObject()
            .Where(package => package.Name.Length > 0 && !(package.Value.TryGetProperty("dev", out var dev) && dev.GetBoolean()))
            .Select(package =>
            {
                var id = package.Name[(package.Name.LastIndexOf("node_modules/", StringComparison.Ordinal) + "node_modules/".Length)..];
                var found = package.Value.GetProperty("version").GetString()!;
                var licence = package.Value.TryGetProperty("license", out var value) ? value.GetString() : null;
                return Component("library", id, found, $"pkg:npm/{id.Replace("@", "%40")}@{found}", licence, null);
            });
        return Document(Component("library", name, version, $"pkg:npm/{name.Replace("@", "%40")}@{version}", manifest.RootElement.GetProperty("license").GetString(), null), components);
    }

    /// <summary>Name and version of the package that a project builds.</summary>
    public static (string Name, string Version) Identity(string root, string project)
    {
        var file = XDocument.Load(Path.Combine(root, project));
        return (file.Descendants("PackageId").Select(element => element.Value).FirstOrDefault() ?? Path.GetFileNameWithoutExtension(project),
            XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants("Version").Single().Value);
    }

    /// <summary>Every packable project.</summary>
    public static IReadOnlyList<string> PackableProjects(string root) =>
        [.. Licences.ShippedProjects(root).Where(project => XDocument.Load(Path.Combine(root, project)).Descendants("IsPackable").Any(element => element.Value == "true"))];

    /// <summary>One entry.</summary>
    public static JsonObject Component(string type, string name, string version, string? purl, string? licence, string? sha512)
    {
        var component = new JsonObject { ["type"] = type, ["name"] = name, ["version"] = version };
        if (purl is not null) (component["bom-ref"], component["purl"]) = (purl, purl);
        if (sha512 is not null) component["hashes"] = new JsonArray(new JsonObject { ["alg"] = "SHA-512", ["content"] = Convert.ToHexStringLower(Convert.FromBase64String(sha512)) });
        if (licence is not null) component["licenses"] = new JsonArray(new JsonObject { ["expression"] = licence });
        return component;
    }

    /// <summary>A document around one thing and what is in it.</summary>
    public static JsonObject Document(JsonObject subject, IEnumerable<JsonObject> components) => new()
    {
        ["bomFormat"] = "CycloneDX",
        ["specVersion"] = "1.6",
        ["version"] = 1,
        ["metadata"] = new JsonObject { ["component"] = subject },
        ["components"] = new JsonArray([.. components.OrderBy(component => (string?)component["name"], StringComparer.Ordinal).ThenBy(component => (string?)component["version"], StringComparer.Ordinal)]),
    };

    /// <summary>Writes a document and returns its path.</summary>
    public static string Write(JsonObject document, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".cdx.json");
        File.WriteAllText(path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
        return path;
    }

    /// <summary>The "name@version" of every library in a document, by package address.</summary>
    public static IReadOnlyList<string> Libraries(JsonNode document, string kind) =>
        [.. document["components"]!.AsArray().Select(component => (string?)component!["purl"]).Where(purl => purl?.StartsWith($"pkg:{kind}/", StringComparison.Ordinal) == true).Select(purl => purl![$"pkg:{kind}/".Length..]).Order(StringComparer.Ordinal)];
}
