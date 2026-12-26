using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>The limits that two programs of their own share through PostgreSQL, with simultaneous calls to both.</summary>
public sealed class SharedLimitProcessTests(PostgresFixture postgres)
{
    private readonly CaseWorld _cases = new();

    [Fact]
    public async Task Two_processes_let_one_thousand_guesses_reach_the_rule_no_more_often_than_the_declared_rate()
    {
        await using var world = await StartAsync();
        await world.HaveRoomInWindowAsync();

        var one = await TwoHosts.CallAsync(1000, index => world.Guess("case.guess", "CAS-1", index, "203.0.113.5"));
        Assert.Equal((10, 990), (one.Count(answer => answer == "403 denied"), one.Count(answer => answer == "429 limited")));

        // The rate is for each address and reference: fifty addresses get fifty times as far, and no further.
        var fifty = await TwoHosts.CallAsync(1000, index => world.Guess("case.guess", "CAS-2", index, $"198.51.100.{index % 50 + 1}"));
        Assert.Equal((500, 500), (fifty.Count(answer => answer == "403 denied"), fifty.Count(answer => answer == "429 limited")));
    }

    [Fact]
    public async Task Two_processes_count_the_calls_of_an_address_together()
    {
        await using var world = await StartAsync();
        await world.HaveRoomInWindowAsync();

        var answers = await TwoHosts.CallAsync(100, index => world.Guess("case.find", $"CAS-{index}", index, "203.0.113.5"));

        Assert.Equal((10, 90), (answers.Count(answer => answer == "403 denied"), answers.Count(answer => answer == "429 limited")));
    }

    [Fact]
    public async Task Two_processes_cannot_give_a_contact_more_than_20_unfinished_jobs()
    {
        await using var world = await StartAsync();

        var answers = await TwoHosts.CallAsync(40, index => world.StartJobAsync(index));

        Assert.Equal((20, 20), (answers.Count(answer => answer == "202 "), answers.Count(answer => answer == "429 limited")));
    }

    private async Task<TwoHosts> StartAsync()
    {
        var product = await _cases.StartAsync(postgres);
        var settings = product.Services.GetRequiredService<IConfiguration>().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        settings.Remove("urls");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        settings[$"CrashHost:{DataversePurpose.Pages}"] = product.Dataverse.Token("pages");
        settings[$"CrashHost:{DataversePurpose.Jobs}"] = product.Dataverse.Token("jobs");
        settings["CrashHost:Limits"] = "true";
        // No worker: the jobs stay unfinished.
        settings["Portaqor:Workers:Roles:0"] = "Api";
        settings["Portaqor:Limits:FailedPublicCall"] = "00:00:00.050";
        // Each process has a limit of its own for an address before that. It must not be the one that counts here.
        settings["Portaqor:Limits:PublicPerAddressPerMinute"] = "100000";
        // The addresses of the visitors come through a proxy.
        settings.Remove("Portaqor:Proxy:None");
        settings["Portaqor:Proxy:KnownNetworks:0"] = "127.0.0.0/8";
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var program = Repository.PathOf("tests", "Portaqor.IntegrationTests", "PageCalls", "CrashHost", "bin", output.Parent!.Name, output.Name, "CrashHost.dll");
        return new TwoHosts(product, await ProductProcess.StartAsync(program, settings), await ProductProcess.StartAsync(program, settings));
    }

    private sealed class TwoHosts(Product product, ProductProcess first, ProductProcess second) : IAsyncDisposable
    {
        public Task HaveRoomInWindowAsync() => LimitWindow.HasLeftAsync(product, TimeSpan.FromSeconds(30));

        /// <summary>Calls at once, in turns to the two processes.</summary>
        public static async Task<IReadOnlyList<string>> CallAsync(int count, Func<int, Task<PageAnswer>> call)
        {
            var outcomes = new string[count];
            await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = 40, CancellationToken = TestContext.Current.CancellationToken },
                async (index, _) => outcomes[index] = (await call(index)).Outcome);
            return outcomes;
        }

        public Task<PageAnswer> Guess(string operation, string number, int index, string address) =>
            new PageCall(Of(index).Url, product.Site.Name, product.Site.Portal.Url, null, $"operations/{operation}", new { number, postcode = $"{index:0000}XX" })
            {
                Change = request => request.Headers.Add("X-Forwarded-For", address),
            }.SendAsync();

        public Task<PageAnswer> StartJobAsync(int index) =>
            new PageCall(Of(index).Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), "jobs/case.wait", new { number = "CAS-1", postcode = "1011AB" }).SendAsync();

        public async ValueTask DisposeAsync()
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
            await product.DisposeAsync();
        }

        // Two calls in a row go to different processes, also those of one address.
        private ProductProcess Of(int index) => index % 2 == 0 ? first : second;
    }
}
