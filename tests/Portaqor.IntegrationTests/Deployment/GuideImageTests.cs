using System.Diagnostics;
using System.Text.RegularExpressions;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Deployment;

/// <summary>
/// The host of docs/guides/installation.md, which is no part of this repository, is made in a folder of its own from the blocks of the guide,
/// published, and built into an image with the guide's own Dockerfile. The image must protect as deploy/Dockerfile does.
/// </summary>
public sealed partial class GuideImageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pq-guide-").FullName;
    private readonly string _image = $"pq-{(Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") ?? "tests").ToLowerInvariant()}-servicedesk:guide";

    public void Dispose()
    {
        Run("docker", "image", "rm", "--force", _image);
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { /* A build server of the SDK can keep a file open for a moment. */ }
    }

    [Fact]
    public async Task The_image_of_the_host_of_the_installation_guide_builds_and_starts()
    {
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run, so no image can be built.");
        var guide = (await File.ReadAllTextAsync(Repository.PathOf("docs", "guides", "installation.md"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        var dockerfile = Block(guide, "dockerfile");

        // The protections of the image of the repository, word for word.
        var shipped = (await File.ReadAllTextAsync(Repository.PathOf("deploy", "Dockerfile"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        foreach (var protection in new[] { Healthcheck().Match(shipped).Value, "USER 1654\n", "ENV DOTNET_EnableDiagnostics=0\n" })
        {
            Assert.NotEmpty(protection);
            Assert.Contains(protection, dockerfile, StringComparison.Ordinal);
        }

        Publish(guide);
        Write("Dockerfile", dockerfile);
        Write(".dockerignore", Block(guide, "text"));
        // What an operator may have in the published folder, and what no image may hold.
        string[] secrets = ["app/certificates/pages.pem", "app/certificates/admin.key", "app/appsettings.json", "app/appsettings.Production.json", "app/signing.pfx"];
        foreach (var secret in secrets) Write(secret, "invented");

        Succeed("docker", "build", "-t", _image, ".");
        Assert.Equal("1654", Succeed("docker", "image", "inspect", "-f", "{{.Config.User}}", _image).Trim());
        var files = Succeed("docker", "run", "--rm", "--read-only", "--entrypoint", "ls", _image, "-AR", "/app");
        Assert.Contains("ServiceDesk.dll", files, StringComparison.Ordinal);
        Assert.All(secrets, secret => Assert.DoesNotContain(Path.GetFileName(secret), files, StringComparison.Ordinal));
        Assert.DoesNotContain("certificates", files, StringComparison.Ordinal);

        // Without settings it stops and names them: it has started as that user with a file system that nothing can write to.
        var (code, output) = Run("docker", "run", "--rm", "--read-only", _image, "check");
        Assert.NotEqual(0, code);
        Assert.Contains("Portaqor:", output, StringComparison.Ordinal);
    }

    /// <summary>Makes the project of step 6 with packages of this build, and publishes it as the guide does.</summary>
    private void Publish(string guide)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        const string version = "1.0.0-dev.gguidetest";
        foreach (var project in new[] { "Portaqor", "Portaqor.Admin" })
            Succeed("dotnet", "pack", Repository.PathOf("src", project, $"{project}.csproj"), "-c", configuration, "--no-build", $"-p:Version={version}", "-o", Path.Combine(_folder, "release"));

        var identity = Regex.Match(File.ReadAllText(Repository.PathOf("Directory.Packages.props")), "\"Azure\\.Identity\" Version=\"([^\"]+)\"").Groups[1].Value;
        Write("nuget.config", Block(guide, "xml"));
        Write("ServiceDesk/ServiceDesk.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings>
                <PortaqorAzureCredentials>true</PortaqorAzureCredentials>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Portaqor" Version="{version}" />
                <PackageReference Include="Portaqor.Admin" Version="{version}" />
                <PackageReference Include="Azure.Identity" Version="{identity}" />
              </ItemGroup>
            </Project>
            """);
        foreach (var file in new[] { "Program.cs", "FirstModule.cs" })
            Write($"ServiceDesk/{file}", Regex.Match(guide, $"<!-- example: file {Regex.Escape(file)} -->\n```csharp\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline).Groups[1].Value);
        Succeed("dotnet", "publish", "ServiceDesk", "-c", "Release", "-o", "app");
    }

    /// <summary>The first block of the guide with this language.</summary>
    private static string Block(string guide, string language)
    {
        var block = Regex.Match(guide, $"^```{language}\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(block.Success, $"installation.md has no {language} block.");
        return block.Groups[1].Value;
    }

    private void Write(string file, string text)
    {
        var path = Path.Combine(_folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Succeed(string program, params string[] arguments)
    {
        var (code, output) = Run(program, arguments);
        Assert.True(code == 0, $"{program} {string.Join(' ', arguments)} ended with {code}:\n{output}");
        return output;
    }

    private (int Code, string Output) Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = _folder, RedirectStandardOutput = true, RedirectStandardError = true };
        // A cache of its own, so that no package of this test stays in the user's. The user's serves the other packages.
        start.Environment["NUGET_PACKAGES"] = Path.Combine(_folder, "packages");
        start.Environment["NUGET_FALLBACK_PACKAGES"] = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } cache
            ? cache : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"{program} did not end.");
        }

        return (process.ExitCode, output.Result + errors.Result);
    }

    [GeneratedRegex("^HEALTHCHECK .*?\n  CMD [^\n]*\n", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Healthcheck();
}
