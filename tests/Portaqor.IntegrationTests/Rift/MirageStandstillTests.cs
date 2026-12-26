using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Alone: it stops the whole sample environment for a minute, which other tests of this process share.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MirageStandstill
{
    public const string Name = "Mirage stands still";
}

/// <summary>What a catch-up does while Dataverse does not answer for a minute, without closing a connection.</summary>
[Collection(MirageStandstill.Name)]
public sealed class MirageStandstillTests(PostgresFixture postgres, MirageFixture mirage)
{
    [Fact]
    public async Task A_catch_up_waits_out_a_minute_without_Dataverse_and_goes_on_at_once()
    {
        var environment = await mirage.EnvironmentAsync();
        var copy = new ConcurrentDictionary<Guid, bool>();
        await using var world = await RiftWorld.StartAsync(
            postgres,
            p => p.CatchUp("orders", "smp_order").Reads("smp_number").Every("0 3 1 1 *").Handle((_, page, _) =>
            {
                foreach (var row in page.Changed) copy[row.Id] = true;
                return Task.CompletedTask;
            }),
            new ProductOptions { Mirage = new MirageSites(environment, "partners") });
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")), TimeSpan.FromSeconds(20));

        Stopwatch since;
        using (environment.Freeze())
        {
            var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
            world.Product.Services.GetRequiredService<IJobControl>().RunSchedule(work, "catchup:orders");
            await work.CommitAsync(RiftWorld.Token);
            await world.WaitForJobsAsync("running", 1);
            await Task.Delay(TimeSpan.FromSeconds(60), RiftWorld.Token);
            Assert.Empty(copy);
            since = Stopwatch.StartNew();
        }

        await world.WaitForJobsAsync("succeeded", 1);
        var after = since.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"Done {after.TotalSeconds:0.0} s after the standstill.");

        // The request that was waiting is answered: no attempt was given up, so nothing waits for a pause between attempts.
        Assert.InRange(after, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal((1, 0), (await world.ScalarAsync<int>("SELECT attempt FROM portaqor.job"), await world.ScalarAsync<int>("SELECT failures FROM portaqor.job")));
        Assert.NotEmpty(copy);
    }
}
