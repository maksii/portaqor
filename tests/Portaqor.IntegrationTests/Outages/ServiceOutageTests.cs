using System.Diagnostics;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.Outages;

/// <summary>The system that Portaqor calls and the receiver of its webhooks are away, while two instances serve pages and jobs.</summary>
public sealed class ServiceOutageTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Work_for_a_system_that_was_away_for_long_goes_on_within_a_minute_after_it_is_back()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = OutageDesk.ManyCalls() });
        var second = await world.AddInstanceAsync();
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-7001;1"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");

        world.Erp.Script.Always(Reply.Drop());
        world.Receiver.Script.Always(Reply.Drop());
        // What needs the other system says at once that it cannot answer. Everything else is as before, and accepts its work.
        foreach (var instance in (Product[])[world.First, second])
        {
            var price = await world.RunAsync(Ada, "order.price", new { orderId = FirstOrder }, on: instance);
            Assert.Equal(("503 unavailable", true), (price.Outcome, price.RetryAfter is not null));
            Assert.Equal(200, (await world.ReadCaseAsync(instance)).Status);
            Assert.Equal(200, (await OutageDesk.HealthAsync(instance)).Status);
        }

        Assert.Equal(200, (await world.ChangeCaseAsync("While the others are away")).Status);
        Assert.Equal(202, (await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } }, on: second)).Status);
        await Eventually.TrueAsync(() => world.Dataverse.Rows("smp_order").Any(row => (string?)row["smp_number"] == "SO-7001"), TimeSpan.FromSeconds(30), "the rows of the file");

        // Hours of an outage, in one step: the job has waited eight times before.
        await Eventually.PassesAsync(async () => Assert.Equal("queued", await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'orders.import'")));
        await world.ScalarAsync<object>("UPDATE portaqor.job SET deferrals = 8, run_after = now() - interval '1 second' WHERE job_type = 'orders.import'");
        // The circuit breaker has closed its pause by now, or it says itself when to come again. Either way the wait is short.
        await Eventually.PassesAsync(async () => Assert.Equal("queued 9", await world.ScalarAsync<string>(
            "SELECT state || ' ' || deferrals FROM portaqor.job WHERE job_type = 'orders.import'")), TimeSpan.FromSeconds(30));
        Assert.InRange(await world.ScalarAsync<double>("SELECT extract(epoch FROM run_after - now())::float8 FROM portaqor.job WHERE job_type = 'orders.import'"), 0, 60);

        var effects = world.Erp.Effects;
        world.Erp.Script.Clear();
        world.Receiver.Script.Clear();
        var back = Stopwatch.StartNew();
        await Eventually.PassesAsync(async () => Assert.Equal("succeeded", await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE job_type = 'orders.import'")),
            TimeSpan.FromMinutes(1));
        TestContext.Current.TestOutputHelper!.WriteLine($"The job went on {back.Elapsed.TotalSeconds:0.0} s after the return.");
        Assert.True(back.Elapsed < TimeSpan.FromMinutes(1), $"{back.Elapsed}");
        Assert.Equal((0, 1), (effects, world.Erp.Effects));
        Assert.Equal(200, (await world.RunAsync(Ada, "order.price", new { orderId = FirstOrder })).Status);
        // A webhook follows its own times, which grow to hours: it is queued until then, and no try of it is lost.
        Assert.Equal(1L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type LIKE 'webhook:%' AND state IN ('queued', 'running', 'succeeded')"));
    }
}
