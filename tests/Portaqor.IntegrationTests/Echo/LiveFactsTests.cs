using Microsoft.Extensions.DependencyInjection;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class LiveFactsTests(PostgresFixture postgres, ITestOutputHelper output)
{
    [Fact]
    public async Task Two_idle_pages_can_share_the_opening_facts_for_five_minutes()
    {
        TimeProvider time = Environment.GetEnvironmentVariable("PORTAQOR_LIVE_FACTS_WALL_TIME") == "1" ? TimeProvider.System : new FastTime(20);
        var ada = Guid.NewGuid();
        var ben = Guid.NewGuid();
        var row = Guid.NewGuid();
        await using var product = await Product.StartAsync(postgres, p =>
            p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline()).MaxDecisionAge(TimeSpan.FromMinutes(30))
                .RecheckEvery(TimeSpan.FromHours(1)).TrackPresence(includeContactIds: true, announceChanges: true),
            new ProductOptions
            {
                Prepare = site =>
                {
                    site.Portal.Time = time;
                    site.Dataverse.Table("smp_Case", _ => { }, name: "smp_Title");
                    site.Dataverse.Add("smp_case", row, new { smp_title = "Pump" });
                    site.Dataverse.Add("contact", ada, new { fullname = "First" });
                    site.Dataverse.Add("contact", ben, new { fullname = "Second" });
                    var role = site.Website.Role("Agent");
                    site.Website.Permission("cases", "smp_case", Scope.Global, Rights.Read, [role]);
                    site.Website.Assign(ada, role).Assign(ben, role);
                },
                Services = services => services.AddSingleton(time),
                Settings = new Dictionary<string, string?>
                {
                    ["Portaqor:Decisions:MaxAge"] = "00:30:00",
                    ["Portaqor:Live:MaxDecisionAge"] = "00:30:00",
                    ["Portaqor:Live:StreamDuration"] = "00:10:00",
                },
            });
        await EchoWorld.IsReadingAsync(product);
        await Product.WaitForChangeListenerAsync(product);
        var topics = new { scopes = new[] { new { name = "case", key = row } } };
        await using var first = await PageStream.OpenAsync(product.Client(ada), "customers", topics);
        await using var second = await PageStream.OpenAsync(product.Client(ben), "customers", topics);
        await Task.WhenAll(first.UntilAsync("ready"), second.UntilAsync("ready"));
        foreach (var page in new[] { first, second }) Assert.Equal("""{"refused":[],"present":true}""", page.Events[0].Data);
        var requests = product.Site.Dataverse.Requests;
        Assert.NotEmpty(requests.For("contact"));
        Assert.NotEmpty(requests.For("smp_case"));
        // Independent health probes ask WhoAmI on idle hosts even with no pages. Count every other request.
        int Facts() => requests.All.Count(request => request.Table != "WhoAmI");
        var start = Facts();
        for (var minute = 1; minute <= 5; minute++)
        {
            await Task.Delay(TimeSpan.FromMinutes(1), time, TestContext.Current.CancellationToken);
            output.WriteLine($"Minute {minute}: {Facts() - start} extra Dataverse data requests, {first.Signs} + {second.Signs} heartbeats.");
            Assert.False(first.HasEnded);
            Assert.False(second.HasEnded);
            Assert.Equal(start, Facts());
        }
        Assert.True(first.Signs > 0);
        Assert.True(second.Signs > 0);
    }
}
