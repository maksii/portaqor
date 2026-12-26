using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Two pages in Chromium, each on an instance of its own. The instance of one of them is killed.</summary>
public sealed class TwoBrowserTests(PostgresFixture postgres)
{
    /// <summary>After several short streams or failures the client pauses for up to 30 seconds, by chance.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_browser_contexts_on_two_instances_see_each_other_also_after_one_instance_was_killed()
    {
        await using var container = await StartBrowserAsync();
        await using var cluster = await LiveCluster.StartAsync(postgres);
        // Streams end with their token, several times during this test.
        cluster.Portal.TokenLifetime = TimeSpan.FromSeconds(5);
        var (first, second) = (await cluster.StartHostAsync(), await cluster.StartHostAsync());
        await using var toFirst = await SwitchProxy.StartAsync(first.Url);
        await using var toSecond = await SwitchProxy.StartAsync(second.Url);
        var (ada, bram) = (cluster.AddContact(), cluster.AddContact());
        await using var driver = LivePage.Run("two-contexts.ts", JsonSerializer.Serialize(new
        {
            browser = $"ws://127.0.0.1:{container.GetMappedPublicPort(3000)}/",
            portal = cluster.Portal.Url.GetLeftPart(UriPartial.Authority),
            clientId = cluster.Portal.ClientId,
            site = "customers",
            pages = new[] { (toFirst, ada), (toSecond, bram) }
                .Select(page => new { api = page.Item1.Url.GetLeftPart(UriPartial.Authority), cookie = cluster.Portal.SignIn(new PortalContact(page.Item2)) }),
        }));
        await driver.UntilAsync("""["open"]""", TimeSpan.FromSeconds(60));
        const int Ada = 0, Bram = 1;
        await ShowsAsync(Ada, "seen.ready > 0", true);
        await ShowsAsync(Bram, "seen.ready > 0", true);
        const string Who = "[...document.querySelectorAll('#who li')].map(entry => entry.textContent).join(', ')";

        // What one page sets, the other one shows, and the other way round.
        await driver.CallAsync("eval", Ada, "portaqor.run('state.set', { room: 'r1', name: 'presence', entry: 'ada', status: 'typing' })");
        await ShowsAsync(Bram, Who, "ada typing");
        await driver.CallAsync("eval", Bram, "portaqor.run('state.set', { room: 'r1', name: 'presence', entry: 'bram', status: 'reading' })");
        await ShowsAsync(Ada, Who, "ada typing, bram reading");
        await ShowsAsync(Bram, Who, "ada typing, bram reading");

        // State that the first instance stored ends, although that instance does no more.
        await driver.CallAsync("eval", Ada, "portaqor.run('state.set', { room: 'r1', name: 'brief', entry: 'ada', status: 'looking' })");
        await ShowsAsync(Bram, Who, "ada typing, bram reading, ada looking");
        await first.KillAsync();
        await ShowsAsync(Bram, Who, "ada typing, bram reading");

        // Messages written while the page of the killed instance has nobody to talk to.
        var writer = cluster.AddContact();
        var sent = 0;
        while (sent < 10) await cluster.DoAsync(second.Url, writer, "say", new { room = LiveCluster.Room, number = ++sent });
        toFirst.Target = second.Url;
        while (sent < 20) await cluster.DoAsync(second.Url, writer, "say", new { room = LiveCluster.Room, number = ++sent });
        var expected = string.Join(',', Enumerable.Range(1, sent));
        const string Numbers = "[...new Set(seen.numbers)].sort((a, b) => a - b).join(',')";
        await ShowsAsync(Ada, Numbers, expected);
        await ShowsAsync(Bram, Numbers, expected);
        await ShowsAsync(Ada, Who, "ada typing, bram reading");

        // Tokens ended meanwhile, and messages after that still arrive on new streams.
        await Eventually.TrueAsync(() => toFirst.Follows.Count(follow => follow.IsStream) >= 3 && toSecond.Follows.Count(follow => follow.IsStream) >= 3,
            3 * Patience, "three streams of each page");
        await cluster.DoAsync(second.Url, writer, "say", new { room = LiveCluster.Room, number = ++sent });
        await ShowsAsync(Ada, Numbers, $"{expected},{sent}");
        await ShowsAsync(Bram, Numbers, $"{expected},{sent}");
        await ShowsAsync(Ada, "seen.resets", 0);
        await ShowsAsync(Bram, "seen.resets", 0);
        Assert.DoesNotContain(driver.Lines, line => line.StartsWith("""["error",""", StringComparison.Ordinal));

        async Task ShowsAsync<T>(int page, string expression, T value)
        {
            var wanted = JsonSerializer.Serialize(value);
            var last = "";
            try
            {
                await Eventually.TrueAsync(async () => (last = (await driver.CallAsync("eval", page, expression)).GetRawText()) == wanted, Patience);
            }
            catch (Xunit.Sdk.XunitException)
            {
                Assert.Fail($"Page {page} shows {last} and not {wanted}.\n{string.Join('\n', driver.Lines.TakeLast(10))}");
            }
        }
    }

    /// <summary>A browser server from Playwright's image, with the version that the client is tested with.</summary>
    private static async Task<IContainer> StartBrowserAsync()
    {
        var modules = Repository.PathOf("src", "client", "node_modules");
        var version = Path.Combine(modules, "playwright-core", "package.json");
        if (!File.Exists(version)) Requirement.Missing("There is no Playwright: run \"npm ci\" in src/client.");
        if (!await PostgresServer.IsDockerAvailableAsync()) Requirement.Missing("Docker does not run.");
        var name = Environment.GetEnvironmentVariable("PORTAQOR_TESTS_NAME") is { Length: > 0 } given ? given : "tests";
        var container = new ContainerBuilder($"mcr.microsoft.com/playwright:v{JsonElement.Parse(await File.ReadAllTextAsync(version, Token)).GetProperty("version").GetString()}-noble")
            .WithName($"pq-{name}-browser-{Guid.NewGuid().ToString("N")[..8]}")
            .WithBindMount(modules, "/node_modules", AccessMode.ReadOnly)
            .WithCommand("node", "/node_modules/playwright-core/cli.js", "run-server", "--port", "3000", "--host", "0.0.0.0")
            .WithPortBinding(3000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Listening on"))
            .Build();
        await container.StartAsync(Token);
        return container;
    }
}
