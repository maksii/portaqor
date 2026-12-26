using System.Globalization;
using Portaqor;
using Portaqor.Admin;

namespace DocExamples;

/// <summary>
/// Starts the program of one document: DOC_EXAMPLE names it, and DOC_SETTINGS names its settings, which Extract.cs writes from its JSON blocks. Environment variables
/// add the secrets that a document leaves to the environment. DOC_FRAGMENTS defaults to this document, can name a guide that
/// only supplies registrations, or be off. DOC_ADMIN=on adds the staff page.
/// </summary>
internal static partial class Harness
{
    public static Task<int> Main(string[] args)
    {
        var document = Environment.GetEnvironmentVariable("DOC_EXAMPLE") ?? "";
        return Programs.TryGetValue(document, out var program) ? program(args) : throw new InvalidOperationException($"DOC_EXAMPLE names no program: '{document}'. Known are {string.Join(", ", Programs.Keys)}.");
    }

    public static void Configure(WebApplicationBuilder builder)
    {
        var document = Environment.GetEnvironmentVariable("DOC_EXAMPLE")!;
        foreach (var file in (Environment.GetEnvironmentVariable("DOC_SETTINGS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "examples", document), file + ".*.json")
                .OrderBy(part => int.Parse(part.Split('.')[^2], CultureInfo.InvariantCulture)).ToList();
            if (parts.Count == 0) throw new InvalidOperationException($"{document} has no settings {file}.");
            foreach (var part in parts) builder.Configuration.AddJsonFile(part, optional: false);
        }
        builder.Configuration.AddEnvironmentVariables();
    }

    public static void Add(PortaqorBuilder portaqor)
    {
        if (Environment.GetEnvironmentVariable("DOC_ADMIN") == "on") portaqor.AddAdmin();
        var source = Environment.GetEnvironmentVariable("DOC_FRAGMENTS");
        if (source == "off") return;
        if (Environment.GetEnvironmentVariable("DOC_STARTER") == "on") Starter.Add(portaqor);
        if (source is not (null or "" or "on")) Fragments[source](portaqor);
        else if (Fragments.TryGetValue(Environment.GetEnvironmentVariable("DOC_EXAMPLE")!, out var fragments)) fragments(portaqor);
    }
}
