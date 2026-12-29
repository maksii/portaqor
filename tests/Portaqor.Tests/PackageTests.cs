using Portaqor.TestKit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;

namespace Portaqor.Tests;

public sealed class PackageTests
{
    [Theory]
    [InlineData("Portaqor", "Cronos", "Microsoft.Bcl.Cryptography", "Microsoft.Extensions.Http.Resilience", "Microsoft.IdentityModel.JsonWebTokens", "Microsoft.IdentityModel.Protocols.OpenIdConnect", "Npgsql")]
    [InlineData("Portaqor.Admin", "Microsoft.AspNetCore.Authentication.OpenIdConnect")]
    [InlineData("Portaqor.Testing")]
    [InlineData("Portaqor.Tool")]
    public void Product_packages_need_no_cloud_and_only_the_agreed_libraries(string project, params string[] agreed)
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "src", project, "packages.lock.json")));
        var packages = file.RootElement.GetProperty("dependencies").EnumerateObject().SelectMany(framework => framework.Value.EnumerateObject()).ToList();

        Assert.DoesNotContain(packages, package => package.Name.StartsWith("Azure.", StringComparison.OrdinalIgnoreCase) || package.Name.StartsWith("Microsoft.Azure.", StringComparison.OrdinalIgnoreCase)
            || package.Name.StartsWith("AWS", StringComparison.OrdinalIgnoreCase) || package.Name.StartsWith("Google.", StringComparison.OrdinalIgnoreCase)
            || package.Name.StartsWith("OpenTelemetry", StringComparison.OrdinalIgnoreCase));
        var direct = packages.Where(package => package.Value.GetProperty("type").GetString() == "Direct").Select(package => package.Name);
        Assert.Empty(direct.Except(agreed, StringComparer.Ordinal));
    }

    [Fact]
    public void Dependencies_are_locked_checked_and_from_one_place()
    {
        Assert.Equal(["nuget.org"], XDocument.Load(Repository.PathOf("nuget.config")).Descendants("packageSources").Elements().Skip(1).Select(source => (string?)source.Attribute("key")));
        Assert.Equal("clear", XDocument.Load(Repository.PathOf("nuget.config")).Descendants("packageSources").Elements().First().Name.LocalName);
        var settings = XDocument.Load(Repository.PathOf("Directory.Build.props")).Descendants("PropertyGroup").Elements().ToDictionary(property => property.Name.LocalName, property => property.Value);
        // A known vulnerability is a warning, also of a package behind another one, and every warning stops the build.
        Assert.Equal(("all", "low", "true", "true"), (settings["NuGetAuditMode"], settings["NuGetAuditLevel"], settings["TreatWarningsAsErrors"], settings["RestorePackagesWithLockFile"]));
        Assert.Equal("true", settings["RestoreLockedMode"]);
        foreach (var project in Directory.EnumerateFiles(Repository.PathOf("src"), "*.csproj", SearchOption.AllDirectories))
        {
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json")), project);
            Assert.DoesNotContain("NoWarn", File.ReadAllText(project), StringComparison.Ordinal);
        }

        using var client = JsonDocument.Parse(File.ReadAllText(Repository.PathOf("src", "client", "package.json")));
        Assert.DoesNotContain(client.RootElement.EnumerateObject(), property => property.Name is "dependencies" or "optionalDependencies" or "peerDependencies" or "bundledDependencies");
        Assert.All(client.RootElement.GetProperty("devDependencies").EnumerateObject(), package => Assert.Matches(@"^\d+\.\d+\.\d+$", package.Value.GetString()));
    }

    /// <summary>Whatever a page or another system sends, there is nothing in the product that could load it as code.</summary>
    [Theory]
    [InlineData(typeof(PortaqorBuilder))]
    [InlineData(typeof(Portaqor.Admin.AdminExtensions))]
    public void The_product_loads_no_code_and_starts_no_program(Type member)
    {
        using var file = new PEReader(File.OpenRead(member.Assembly.Location));
        var metadata = file.GetMetadataReader();
        var used = metadata.MemberReferences.Select(metadata.GetMemberReference).Where(reference => reference.Parent.Kind is HandleKind.TypeReference).Select(reference =>
        {
            var type = metadata.GetTypeReference((TypeReferenceHandle)reference.Parent);
            return $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}.{metadata.GetString(reference.Name)}";
        }).ToList();

        Assert.True(used.Count > 100);
        Assert.DoesNotContain(used, name => name.StartsWith("System.Reflection.Assembly.Load", StringComparison.Ordinal) || name.StartsWith("System.Runtime.Loader.", StringComparison.Ordinal)
            || name.StartsWith("System.Reflection.Emit.", StringComparison.Ordinal) || name.StartsWith("System.Diagnostics.Process.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.CodeAnalysis.", StringComparison.Ordinal) || name is "System.Type.GetType" or "System.Activator.CreateInstanceFrom");
    }

    private static string SourceFile([CallerFilePath] string path = "") => path;
}
