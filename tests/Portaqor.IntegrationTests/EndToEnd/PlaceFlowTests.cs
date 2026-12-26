using System.Net.Http.Json;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>Several portals and environments, and what happens while PostgreSQL or Dataverse is away.</summary>
public sealed class PlaceFlowTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Ada's contact ID belongs to somebody else in the other environment, and case C-1001 has the same ID there.</summary>
    [Fact]
    public async Task Portals_and_environments_share_nothing()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { HasMorePortals = true });
        var key = PageCall.NewKey();

        Assert.Equal(["C-1001", "C-1002"], await NumbersAsync("customers"));
        // The same person without a role, and another person with the same ID.
        Assert.Equal(["C-1001"], await NumbersAsync("partners"));
        Assert.Equal(["C-1103"], await NumbersAsync("shop"));
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.read", new { id = OfAda }, site: "shop")).Outcome);

        // One key in three places is three calls.
        List<Guid> created = [];
        foreach (var site in (string[])["customers", "partners", "shop"])
        {
            var answer = await world.RunAsync(Ada, "case.create", new { title = "The same everywhere", description = "" }, key, site: site);
            Assert.True(answer.Status == 200, answer.Text);
            created.Add(answer.Json.GetProperty("id").GetGuid());
        }

        Assert.Equal(3, created.Distinct().Count());
        Assert.Equal((2, 1), (Rows(world.Dataverse), Rows(world.Other)));

        // A token counts only for its portal, also on the portal of the same Dataverse.
        foreach (var site in (string[])["partners", "shop"])
        {
            using var client = world.Client(Ada);
            client.DefaultRequestHeaders.Remove("Origin");
            client.DefaultRequestHeaders.Add("Origin", world.Site(site).Portal.Url.GetLeftPart(UriPartial.Authority));
            using var foreign = await client.PostAsJsonAsync($"/v1/{site}/operations/case.list", new { }, Token);
            Assert.Equal(401, (int)foreign.StatusCode);
        }

        // Live updates stay in their environment and on their portal.
        await using var here = await world.OpenAsync(Ada, cases: [OfAda]);
        await using var there = await world.OpenAsync(Ada, cases: [Case(103)], site: "shop");
        await using var beside = await world.OpenAsync(Ada, cases: [OfAda], site: "partners");
        Assert.Equal(200, (await world.RunAsync(Ada, "case.comment", new { caseId = OfAda, text = "Only here" })).Status);
        await here.UntilAsync("message");
        await Task.Delay(300, Token);
        Assert.All([there, beside], stream => Assert.Single(stream.Events));

        // Every stored row says where it belongs.
        Assert.Equal(
            "main/customers main/partners other/shop",
            await world.ScalarAsync<string>("SELECT string_agg(place, ' ' ORDER BY place) FROM (SELECT DISTINCT environment || '/' || site AS place FROM portaqor.audit_entry) p"));

        static int Rows(FakeDataverse dataverse) => dataverse.Rows("smp_case").Count(row => (string?)row["smp_title"] == "The same everywhere");

        async Task<List<string?>> NumbersAsync(string site) =>
            [.. (await world.RunAsync(Ada, "case.list", new { }, site: site)).Json.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("smp_number").GetString())];
    }

    [Fact]
    public async Task While_PostgreSQL_is_away_pages_read_and_later_everything_goes_on()
    {
        var direct = await Schema.CreateDatabaseAsync(postgres);
        var target = new NpgsqlConnectionStringBuilder(direct) { Timeout = 5 };
        await using var cut = new CutConnection(target.Port);
        target.Port = cut.Port;
        await using var world = await StartAsync(postgres, new DeskOptions { Database = target.ConnectionString, Settings = { ["Test:Database"] = direct } });
        await using var page = await world.OpenAsync(Ada, cases: [OfAda]);
        Assert.Equal(200, (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Status);

        cut.IsDown = true;
        Assert.Equal(200, (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Status);
        var write = await world.RunAsync(Ada, "case.create", new { title = "While it is away", description = "" });
        Assert.Equal(("503 unavailable", true), (write.Outcome, write.RetryAfter is not null));
        Assert.Equal("503 unavailable", (await world.RunAsync(null, "case.status", new { caseNumber = "C-1001", postcode = "90101", captcha = "person" })).Outcome);
        Assert.DoesNotContain(world.Dataverse.Rows("smp_case"), row => (string?)row["smp_title"] == "While it is away");
        using (var client = world.Client(null))
        {
            foreach (var path in (string[])["live", "ready"]) Assert.Equal(200, (int)(await client.GetAsync(new Uri($"/health/{path}", UriKind.Relative), Token)).StatusCode);
            var dependencies = await PageAnswer.ReadAsync(await client.GetAsync(new Uri("/health/dependencies", UriKind.Relative), Token));
            Assert.Equal((503, """{"dataverse":"available","postgresql":"unavailable"}"""), (dependencies.Status, dependencies.Text));
        }

        cut.IsDown = false;
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.RunAsync(Ada, "case.comment", new { caseId = OfAda, text = "Back again" })).Status), TimeSpan.FromSeconds(20));
        // The page was not closed, and hears of what happens now.
        await page.UntilAsync("message", TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task While_Dataverse_is_away_calls_say_so_and_jobs_wait()
    {
        await using var world = await StartAsync(postgres);
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-5001;1.50"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");

        world.Dataverse.Available = false;
        var read = await world.RunAsync(Ada, "case.read", new { id = OfAda });
        Assert.Equal(("503 unavailable", true), (read.Outcome, read.RetryAfter is not null));
        // The approval is stored directly, as its page would be refused now: nobody knows the role of Bram.
        Assert.Equal("503 unavailable", (await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } })).Outcome);

        world.Dataverse.Available = true;
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.RunAsync(Ada, "case.read", new { id = OfAda })).Status), TimeSpan.FromSeconds(20));
        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        Assert.True(approved.Status < 300, approved.Text);
        await world.WaitForJobAsync(Ada, job, "succeeded");
        Assert.Equal(0, await world.ScalarAsync<int>("SELECT failures FROM portaqor.job WHERE id = $1", job));
    }
}
