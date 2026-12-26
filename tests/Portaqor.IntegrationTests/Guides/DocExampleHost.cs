using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Guides;

/// <summary>The program of one document, which tests/DocExamples compiles from its code blocks.</summary>
internal static class DocExampleHost
{
    public static Task<ProductProcess> StartAsync(string document, string settings, IDictionary<string, string?> environment, string[] arguments, string? ready)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Repository.PathOf("tests", "DocExamples", "bin", output.Parent!.Name, output.Name, "DocExamples.dll");
        var all = new Dictionary<string, string?>(environment)
        {
            ["DOC_EXAMPLE"] = document,
            ["DOC_SETTINGS"] = settings,
        };
        return ProductProcess.StartAsync(program, all, arguments, ready, name: document);
    }

    /// <summary>Runs a command, such as <c>upgrade</c>, and fails when it does not end with 0.</summary>
    public static async Task RunAsync(string document, string settings, IDictionary<string, string?> environment, params string[] arguments)
    {
        await using var command = await StartAsync(document, settings, environment, arguments, ready: null);
        var exit = await command.WaitForExitAsync(TimeSpan.FromSeconds(60));
        Assert.True(exit == 0, $"{document} {string.Join(' ', arguments)} ended with {exit}:\n{string.Join('\n', command.Output)}");
    }
}
