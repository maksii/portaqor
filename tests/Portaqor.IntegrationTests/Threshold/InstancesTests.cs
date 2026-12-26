using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Two instances of the whole product with one database. One changes a grant, and the other one has the old grant in its memory.</summary>
public sealed class InstancesTests(PostgresFixture postgres)
{
    /// <summary>Ten tables with grants, each with its own path. One path is cleared at most once a second, so changes take turns.</summary>
    private const int Lanes = 10;

    private readonly Guid[] _grants = new Guid[Lanes];
    private Guid _ada, _case;

    internal sealed record GrantInput(Guid GrantId, bool Works);

    private static Dictionary<string, string?> Settings(string maxAge)
    {
        var settings = new Dictionary<string, string?> { ["Portaqor:Limits:PerMinute"] = "100000", ["Portaqor:Decisions:MaxAge"] = maxAge };
        for (var lane = 0; lane < Lanes; lane++)
        {
            foreach (var (key, value) in PathTests.Settings($"granted-{lane}", "read", $"smp_access{lane} via smp_contactid | statecode = 0", "smp_region via smp_regionid+", "smp_case via smp_regionid")) settings.Add(key, value);
        }

        return settings;
    }

    private Task<Product> StartAsync(string maxAge) => Product.StartAsync(
        postgres,
        p =>
        {
            for (var lane = 0; lane < Lanes; lane++)
            {
                p.Operation<GrantInput, None>($"grant.{lane}").OnRecord($"smp_access{lane}", input => input.GrantId, Privilege.Write).Writes("statecode", "statuscode").ChangesAccess("statecode").Allow(Rule.SignedIn()).Handle(
                    async (context, input, token) =>
                    {
                        await context.Record.UpdateAsync(new { statecode = input.Works ? 0 : 1, statuscode = input.Works ? 1 : 2 }, token);
                        return None.Value;
                    });
                p.Operation<CaseInput, None>($"case.{lane}").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Path($"granted-{lane}")).ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
            }
        },
        new ProductOptions
        {
            Settings = Settings(maxAge),
            Prepare = site =>
            {
                var d = site.Dataverse;
                d.Table("smp_Region", t => t.Lookup("smp_ParentId", "smp_region", "smp_region_parent", hierarchical: true), name: "smp_Name");
                d.Table("smp_Case", t => t.Lookup("smp_RegionId", "smp_region", "smp_region_smp_case"), name: "smp_Title");
                var region = d.Add("smp_region", new { smp_name = "coast" });
                _ada = d.Add("contact", new { firstname = "Ada" });
                _case = d.Add("smp_case", new { smp_title = "case", smp_regionid = region });
                for (var lane = 0; lane < Lanes; lane++)
                {
                    var name = $"smp_access{lane}";
                    d.Table(name, t => t.Lookup("smp_ContactId", "contact", $"smp_contact_{name}").Lookup("smp_RegionId", "smp_region", $"smp_region_{name}"), name: "smp_Name");
                    _grants[lane] = d.Add(name, new { smp_contactid = _ada, smp_regionid = region });
                }
            },
        });

    private async Task<bool> MayAsync(HttpClient client, int lane)
    {
        using var response = await client.PostAsJsonAsync($"/v1/customers/operations/case.{lane}", new { caseId = _case }, AccessWorld.Token);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync(AccessWorld.Token));
        return response.IsSuccessStatusCode;
    }

    private async Task SetAsync(HttpClient client, int lane, bool works)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/operations/grant.{lane}") { Content = JsonContent.Create(new { grantId = _grants[lane], works }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        using var response = await client.SendAsync(request, AccessWorld.Token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(AccessWorld.Token));
    }

    /// <summary>Times since the answer to the change: of the last question that got the old answer, and of the first that got the new one.</summary>
    private async Task<(TimeSpan Old, TimeSpan New)> UntilAsync(HttpClient client, int lane, bool works)
    {
        var watch = Stopwatch.StartNew();
        var old = TimeSpan.Zero;
        while (true)
        {
            var asked = watch.Elapsed;
            if (await MayAsync(client, lane) == works) return (old, asked);
            old = asked;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The other instance never noticed.");
            await Task.Delay(20, AccessWorld.Token);
        }
    }

    [Fact]
    public async Task A_change_on_one_instance_counts_on_the_other_within_a_second()
    {
        await using var first = await StartAsync("00:01:00");
        await using var second = await first.StartAnotherAsync();
        using HttpClient here = first.Client(_ada), there = second.Client(_ada);
        var times = (await Task.WhenAll(Enumerable.Range(0, Lanes).Select(async lane =>
        {
            Assert.True(await MayAsync(there, lane));
            var own = new List<TimeSpan>();
            for (var i = 0; i < 10; i++)
            {
                await SetAsync(here, lane, i % 2 == 1);
                own.Add((await UntilAsync(there, lane, i % 2 == 1)).New);
                await Task.Delay(1100, AccessWorld.Token);
            }

            return own;
        }))).SelectMany(own => own).Order().ToList();
        TestContext.Current.TestOutputHelper!.WriteLine($"Middle {times[50].TotalMilliseconds:0} ms, 95 of 100 below {times[95].TotalMilliseconds:0} ms, longest {times[99].TotalMilliseconds:0} ms.");
        Assert.InRange(times[95], TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    /// <summary>Without the doorbell only the age helps.</summary>
    [Fact]
    public async Task Without_hints_the_change_counts_when_the_facts_are_too_old()
    {
        await using var first = await StartAsync("00:00:05");
        await using var deaf = await first.StartAnotherAsync(new ProductOptions { Database = first.Database, Sites = first.Sites, Settings = Settings("00:00:05"), Services = services => services.AddSingleton<IChangeSignal, SilentSignal>() });
        using HttpClient here = first.Client(_ada), there = deaf.Client(_ada);
        Assert.True(await MayAsync(there, 0));
        await SetAsync(here, 0, false);
        // The old grant still counts there, which is what the age allows, or this test would prove nothing.
        Assert.True(await MayAsync(there, 0));
        var (old, changed) = await UntilAsync(there, 0, false);
        Assert.InRange(old, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.InRange(changed, TimeSpan.FromSeconds(1), TimeSpan.MaxValue);
    }

    private sealed class SilentSignal : IChangeSignal
    {
        public void Ring(string hint) { }

        public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null)
        {
            connected?.Invoke();
            return new MemoryStream();
        }
    }
}
