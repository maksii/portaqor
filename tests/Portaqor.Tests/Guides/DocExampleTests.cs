using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.TestKit;

namespace Portaqor.Tests.Guides;

/// <summary>
/// The examples of docs/contracts.md and of the guides, which tests/DocExamples compiles, are started with the settings of their documents. A
/// command that does not exist ends with 2 only after settings and registrations are valid. DocExampleRunTests runs them.
/// </summary>
public sealed partial class DocExampleTests
{
    [Theory]
    // The short settings and the settings for several sites stand alone. The whole settings take the code blocks of the document with them.
    // settings-1 is the short configuration: the program gets it with the connection string and the token identities of its hook only.
    [InlineData("Contracts", "settings-1", false, false)]
    [InlineData("Contracts", "settings-2", false, false)]
    [InlineData("Contracts", "settings-1,settings-3,settings-4", true, false)]
    [InlineData("Contracts", "settings-1,settings-3,settings-4", true, true)]
    public async Task The_examples_of_the_reference_start(string document, string settings, bool fragments, bool admin) =>
        await StartsAsync(document, settings, fragments, admin);

    [Theory]
    [MemberData(nameof(GuidePrograms))]
    public async Task The_programs_of_the_guides_start(string document) => await StartsAsync(document, "appsettings", fragments: true, admin: false);

    public static TheoryData<string> GuidePrograms() => new(Guides()
        .Where(guide => Blocks(guide).Any(block => block.Language == "csharp" && block.Code.Contains("WebApplication.CreateBuilder", StringComparison.Ordinal) && block.Marker != "none"))
        .Select(Name));

    [Fact]
    public void Every_JSON_example_parses()
    {
        var documents = Guides().Append(Repository.PathOf("docs", "contracts.md"));
        var blocks = documents.SelectMany(path => Blocks(path).Select(block => (path, block))).Where(item => item.block.Language == "json" && item.block.Marker != "none").ToList();
        Assert.True(blocks.Count > 5, "No JSON blocks were found.");
        Assert.All(blocks, item =>
        {
            var problem = Record.Exception(() => JsonDocument.Parse(item.block.Code, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }).Dispose());
            Assert.True(problem is null, $"{Path.GetFileName(item.path)}({item.block.Line}): {problem?.Message}");
        });
    }

    /// <summary>
    /// tests/DocExamples compiles the C# of the reference, the home page and the guides. Elsewhere in the documents of a reader there is none,
    /// except the two fragments of the Power Automate page, whose handler is left out.
    /// </summary>
    [Fact]
    public void No_CSharp_example_stands_where_nothing_compiles_it()
    {
        var documents = new[] { Repository.PathOf("README.md"), Repository.PathOf("src", "client", "README.md") }
            .Concat(Directory.GetFiles(Repository.PathOf("deploy"), "README.md", SearchOption.AllDirectories))
            .Concat(Directory.GetFiles(Repository.PathOf("samples"), "README.md", SearchOption.AllDirectories));
        Assert.Equal([Repository.PathOf("deploy", "power-automate", "README.md")],
            documents.Where(path => Blocks(path).Any(block => block.Language is "csharp" or "cs")));
    }

    private static async Task StartsAsync(string document, string settings, bool fragments, bool admin)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Repository.PathOf("tests", "DocExamples", "bin", output.Parent!.Name, output.Name, "DocExamples.dll");
        var environment = fragments && document == "Contracts" ? DocExampleSettings.WithSecrets() : DocExampleSettings.Basics();
        environment["DOC_EXAMPLE"] = document;
        environment["DOC_SETTINGS"] = settings;
        environment["DOC_FRAGMENTS"] = fragments ? "on" : "off";
        environment["DOC_ADMIN"] = admin ? "on" : "off";
        environment["DOTNET_ENVIRONMENT"] = "Production";
        if (admin)
        {
            environment["Portaqor:Admin:PublicUrl"] = "https://api.example.com";
            environment["Portaqor:Admin:TenantId"] = "11111111-1111-1111-1111-111111111111";
            environment["Portaqor:Admin:ClientId"] = "invented-client";
            environment["Portaqor:Admin:ClientSecret"] = "invented-secret";
        }

        await using var host = await ProductProcess.StartAsync(program, environment, ["nonsense"], ready: null, name: $"{document} with {settings}");
        var exit = await host.WaitForExitAsync(TimeSpan.FromSeconds(60));
        Assert.True(exit == 2, $"{document} with {settings} ended with {exit}:\n{string.Join('\n', host.Output)}");
    }

    private static string[] Guides() => Directory.Exists(Repository.PathOf("docs", "guides")) ? Directory.GetFiles(Repository.PathOf("docs", "guides"), "*.md") : [];

    private static string Name(string path) => string.Concat(Path.GetFileNameWithoutExtension(path).Split('-').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    /// <summary>The fenced blocks, with the comment on the line before each, as Extract.cs of tests/DocExamples reads them.</summary>
    private static List<(string Language, string Code, string? Marker, int Line)> Blocks(string path) =>
        [.. Fences().Matches(File.ReadAllText(path).ReplaceLineEndings("\n")).Select(match => (
            match.Groups["language"].Value,
            match.Groups["code"].Value,
            match.Groups["marker"].Success ? match.Groups["marker"].Value : null,
            0))];

    [GeneratedRegex(@"(?:^[ \t]*<!-- example: (?<marker>.+?) -->\n(?:[ \t]*\n)*)?^(?<indent>[ \t]*)```(?<language>\w*)\n(?<code>.*?)^[ \t]*```[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fences();
}
