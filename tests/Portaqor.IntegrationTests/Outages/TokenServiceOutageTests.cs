using System.Diagnostics;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.Outages;

/// <summary>The service that gives the tokens of Dataverse is away, and one of two instances is restarted meanwhile.</summary>
public sealed class TokenServiceOutageTests(PostgresFixture postgres)
{
    [Fact]
    public async Task An_instance_that_starts_without_a_token_service_accepts_nothing_that_it_cannot_keep_and_goes_on_when_it_returns()
    {
        var isAway = false;
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = OutageDesk.ManyCalls(), IsTokenServiceAway = () => Volatile.Read(ref isAway) });
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-7001;1"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");
        Assert.Equal(200, (await world.ReadCaseAsync()).Status);

        Volatile.Write(ref isAway, true);
        var restarted = await world.AddInstanceAsync();

        // Who has a token goes on with it. Who has none says that it cannot answer now.
        Assert.Equal(200, (await world.ReadCaseAsync()).Status);
        var read = await world.ReadCaseAsync(restarted);
        Assert.Equal(("503 unavailable", true), (read.Outcome, read.RetryAfter is not null));
        Assert.Equal("503 unavailable", (await world.CreateCaseAsync("Too early", restarted)).Outcome);
        var health = await OutageDesk.HealthAsync(restarted);
        Assert.Equal(503, health.Status);
        Assert.DoesNotContain("token service", health.Body, StringComparison.Ordinal);
        Assert.Contains(restarted.Logs.Entries, line => line.Contains("gave no token", StringComparison.Ordinal));
        var shipped = await world.ShipAsync("SO-7100", restarted);
        TestContext.Current.TestOutputHelper!.WriteLine($"The restarted instance answers an event with {shipped.Status}, ready {(await OutageDesk.HealthAsync(restarted, "ready")).Status}.");
        Assert.True(shipped is (202, _) or (503, true), $"{shipped}");
        Assert.Equal(202, (await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } })).Status);

        Volatile.Write(ref isAway, false);
        var back = Stopwatch.StartNew();
        var limit = TimeSpan.FromMinutes(1);
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.ReadCaseAsync(restarted)).Status), limit);
        await Eventually.PassesAsync(async () => Assert.Equal(200, (await OutageDesk.HealthAsync(restarted)).Status), limit);
        // The other system sends again what was not accepted.
        if (shipped.Status != 202) Assert.Equal(202, (await world.ShipAsync("SO-7100", restarted)).Status);
        foreach (var number in (string[])["SO-7001", "SO-7100"]) await world.ShippedAsync(number, limit);
        await world.WaitForJobAsync(Ada, job, "succeeded");
        TestContext.Current.TestOutputHelper!.WriteLine($"Everything went on {back.Elapsed.TotalSeconds:0.0} s after the return.");
        Assert.True(back.Elapsed < limit, $"{back.Elapsed}");
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0 OR state IN ('failed', 'cancelled')"));
    }
}
