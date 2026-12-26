using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Mistakes of integrations that are found at the start, and a catch-up through the real connection.</summary>
public sealed class RiftStartTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly FakePortal _portal = new();
    private FakeDataverse _dataverse = null!;

    public async ValueTask InitializeAsync()
    {
        await _portal.StartAsync();
        _dataverse = await new FakeDataverse("main").StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _dataverse.DisposeAsync();
        await _portal.DisposeAsync();
    }

    [Fact]
    public async Task A_catch_up_of_a_table_without_change_tracking_stops_the_start()
    {
        _dataverse.Table("smp_Case", _ => { }, name: "smp_Title");

        var error = await Assert.ThrowsAsync<PortaqorStartupException>(() => StartAsync((_, _) => Task.CompletedTask));

        Assert.Contains("main: catch-up cases: change tracking is off for 'smp_case'.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_certificate_that_cannot_be_read_stops_the_start()
    {
        var error = await Assert.ThrowsAsync<PortaqorStartupException>(() => RiftWorld.StartAsync(postgres, p => p.Service("erp", ServiceSignIn.ClientCredentials()), new Dictionary<string, string?>
        {
            ["Portaqor:Services:erp:Url"] = "https://erp.example.com/", ["Portaqor:Services:erp:TokenUrl"] = "https://login.example.com/token", ["Portaqor:Services:erp:ClientId"] = "portaqor",
            ["Portaqor:Services:erp:Scope"] = "orders", ["Portaqor:Services:erp:Certificate:File"] = "missing.pem",
        }));

        Assert.Contains("Portaqor:Services:erp:Certificate has no usable certificate", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_id_that_the_provider_may_not_sign_is_a_notice()
    {
        await using var world = await RiftWorld.StartAsync(
            postgres, p => p.Caller("provider", CallerSignIn.HmacSha256(_ => null)).Event<OrderChanged>("order").EventIdHeader("X-Event").Handle((_, _, _) => Task.CompletedTask),
            new Dictionary<string, string?> { ["Portaqor:Callers:provider:Secrets"] = "0123456789-0123456789-0123456789" });

        Assert.Contains(world.Product.Logs.Entries, line => line.StartsWith("Warning", StringComparison.Ordinal) && line.Contains("caller provider, event order", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_catch_up_reads_changes_deletions_and_after_a_long_time_everything()
    {
        _dataverse.Table("smp_Case", table => table.ChangeTracking(), name: "smp_Title");
        var (first, second) = (_dataverse.Add("smp_case", new { smp_title = "one" }), _dataverse.Add("smp_case", new { smp_title = "two" }));
        var pages = new ConcurrentQueue<ChangeSet>();
        await using var world = await StartAsync((page, _) =>
        {
            pages.Enqueue(page);
            return Task.CompletedTask;
        });

        await RunAsync(world, 1);
        Assert.Equal([(first, "one"), (second, "two")], Rows(Take()).OrderBy(row => row.Title));

        _dataverse.Update("smp_case", first, new { smp_title = "changed" });
        _dataverse.Delete("smp_case", second);
        await RunAsync(world, 2);
        var changed = Take();
        Assert.Equal([(first, "changed")], Rows(changed));
        Assert.Equal([second], changed.SelectMany(page => page.Deleted));
        Assert.All(changed, page => Assert.False(page.FullRead));

        _dataverse.ExpireChangeTracking();
        await RunAsync(world, 3);
        var again = Take();
        Assert.All(again, page => Assert.True(page.FullRead));
        Assert.Equal([(first, "changed")], Rows(again));

        List<ChangeSet> Take()
        {
            var taken = pages.ToList();
            pages.Clear();
            return taken;
        }

        static IEnumerable<(Guid Id, string? Title)> Rows(List<ChangeSet> pages) => pages.SelectMany(page => page.Changed).Select(row => (row.Id, row.Get<string>("smp_title"))).ToList();
    }

    private static async Task RunAsync(RiftWorld world, int count)
    {
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule")), TimeSpan.FromSeconds(20));
        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        world.Product.Services.GetRequiredService<IJobControl>().RunSchedule(work, "catchup:cases");
        await work.CommitAsync(RiftWorld.Token);
        await world.WaitForJobsAsync("succeeded", count);
    }

    private Task<RiftWorld> StartAsync(Func<ChangeSet, CancellationToken, Task> handler) => RiftWorld.StartAsync(
        postgres, p => p.CatchUp("cases", "smp_case").Reads("smp_title").Every("0 3 1 1 *").Handle((_, page, token) => handler(page, token)),
        sites: [new ProductSite("customers", _dataverse, _dataverse.Site("customers", DataModel.Standard), _portal)], runsJobs: true);
}
