using CrashHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>A server that ends in the middle of a call. Alone, because it waits for the end of a time limit.</summary>
public sealed class CrashTests(PostgresFixture postgres)
{
    private readonly CaseWorld _cases = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_that_is_killed_after_its_write_never_causes_a_second_run()
    {
        await using var product = await _cases.StartAsync(postgres);
        var settings = product.Services.GetRequiredService<IConfiguration>().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        // It gets an address of its own.
        settings.Remove("urls");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        settings[$"CrashHost:{DataversePurpose.Pages}"] = product.Dataverse.Token("pages");
        settings[$"CrashHost:{DataversePurpose.Jobs}"] = product.Dataverse.Token("jobs");
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Repository.PathOf("tests", "Portaqor.IntegrationTests", "PageCalls", "CrashHost", "bin", output.Parent!.Name, output.Name, "CrashHost.dll");
        await using var other = await ProductProcess.StartAsync(program, settings);
        var key = PageWorld.NewKey();
        var input = new Note(Case, Registrations.Hangs);

        var lost = RunAsync(product.Site, other.Url, input, key);
        await Eventually.TrueAsync(() => WritesOf(product.Dataverse) == 1);
        var started = DateTime.UtcNow;
        await other.KillAsync();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => lost);

        // On another server: first nobody knows whether the work still runs, and after its time limit that nobody will ever know.
        Assert.Equal("409 in_progress", (await RunAsync(product.Site, product.Url, input, key)).Outcome);
        PageAnswer answer;
        do
        {
            await Task.Delay(500, Token);
            answer = await RunAsync(product.Site, product.Url, input, key);
        }
        while (answer.Outcome == "409 in_progress" && DateTime.UtcNow - started < TimeSpan.FromSeconds(40));

        Assert.Equal("409 outcome_unknown", answer.Outcome);
        // The limit of 3 seconds and 15 more.
        Assert.InRange((DateTime.UtcNow - started).TotalSeconds, 15, 22);
        Assert.Equal(1, WritesOf(product.Dataverse));
    }
}
