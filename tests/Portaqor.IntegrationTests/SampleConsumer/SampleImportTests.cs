using System.Net;
using System.Text;
using System.Text.Json;
using Portaqor.IntegrationTests.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.SampleConsumer;

/// <summary>The import of orders of the sample: from a file to rows in Dataverse, with an approval, and the file gone afterwards.</summary>
[Collection(MirageGroup.Name)]
public sealed class SampleImportTests(PostgresFixture postgres, MirageFixture mirage)
{
    private const string Folder = "Sample:Files:Folder";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_file_becomes_orders_after_somebody_else_approved_and_is_deleted()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync(), new Dictionary<string, string?> { [Folder] = "{folder}/files" });
        var files = Path.Combine(host.Folder, "files");
        var north = await AccountAsync(host, "Fernhollow North");

        // Only checking the file writes nothing and asks nobody.
        var csv = Csv("SO-2001;10.5", "SO-2002;7", "SO-1003;3", "not an order");
        var checking = await StartAsync(host, north, dryRun: true, "orders.csv", csv);
        Assert.Equal((0, 1), Result(await host.WaitForJobAsync("ada", "customers", checking, ["succeeded"])));
        Assert.Empty(await OrdersAsync(host, "SO-2001"));

        // The file is stored while the job waits, in the folder that the settings name.
        var job = await StartAsync(host, north, dryRun: false, "orders.csv", csv);
        await host.WaitForJobAsync("ada", "customers", job, ["waiting"]);
        Assert.Single(Directory.GetFiles(files));
        await host.SendInputAsync("bram", "customers", job, new { accepted = true, comment = "fine" });

        // SO-1003 is an order of another account: its number exists, and nothing was imported for it.
        Assert.Equal((2, 2), Result(await host.WaitForJobAsync("ada", "customers", job, ["succeeded"])));
        var order = Assert.Single(await OrdersAsync(host, "SO-2001"));
        Assert.Equal((north, 10.5m), (order.GetProperty("_smp_accountid_value").GetGuid(), order.GetProperty("smp_total").GetDecimal()));
        Assert.Equal(1250m, Assert.Single(await OrdersAsync(host, "SO-1003")).GetProperty("smp_total").GetDecimal());
        await Eventually.TrueAsync(() => Directory.GetFiles(files).Length == 0, what: "the file to be deleted");
        Assert.Contains(await host.ErpReceivedAsync(), call => call.StartsWith("import ", StringComparison.Ordinal) && call.Contains("\"orders\":2", StringComparison.Ordinal));

        // The same file again: its two orders exist already, and that counts as created.
        var again = await StartAsync(host, north, dryRun: false, "orders.csv", csv);
        await host.WaitForJobAsync("ada", "customers", again, ["waiting"]);
        await host.SendInputAsync("bram", "customers", again, new { accepted = true });
        Assert.Equal((2, 2), Result(await host.WaitForJobAsync("ada", "customers", again, ["succeeded"])));
        Assert.Single(await OrdersAsync(host, "SO-2001"));
    }

    [Fact]
    public async Task An_excel_file_is_imported_the_same_way_and_only_for_the_own_account()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync());
        var north = await AccountAsync(host, "Fernhollow North");

        var job = await StartAsync(host, north, dryRun: false, "orders.xlsx", Spreadsheets.Orders(("SO-3001", 5), ("SO-3002", 6.25m), ("SO-3003", 7)));
        await host.WaitForJobAsync("ada", "customers", job, ["waiting"]);
        await host.SendInputAsync("bram", "customers", job, new { accepted = true });
        Assert.Equal((3, 0), Result(await host.WaitForJobAsync("ada", "customers", job, ["succeeded"])));
        Assert.Equal(6.25m, Assert.Single(await OrdersAsync(host, "SO-3002")).GetProperty("smp_total").GetDecimal());

        // Her role for orders reaches her own account only, not the depot below it.
        var depot = await AccountAsync(host, "Fernhollow North Depot");
        var refused = await host.StartJobAsync("ada", "customers", "orders.import", new { accountId = depot, dryRun = false }, ("orders.csv", Csv("SO-4001;1")));
        Assert.Equal("403 denied", refused.Outcome);
        // Only the two types, with the content that fits them.
        var other = await host.StartJobAsync("ada", "customers", "orders.import", new { accountId = north, dryRun = false }, ("orders.txt", Csv("SO-4001;1")));
        Assert.Equal("415 wrong_type", other.Outcome);
        var disguised = await host.StartJobAsync("ada", "customers", "orders.import", new { accountId = north, dryRun = false }, ("orders.xlsx", Csv("SO-4001;1")));
        Assert.Equal("415 wrong_type", disguised.Outcome);
    }

    [Fact]
    public async Task A_small_file_that_unpacks_to_a_gigabyte_is_refused()
    {
        await using var host = await SampleHost.StartAsync(postgres, await mirage.EnvironmentAsync(), new Dictionary<string, string?> { [Folder] = "{folder}/files" });
        var north = await AccountAsync(host, "Fernhollow North");
        var bomb = Spreadsheets.Bomb(1024);
        Assert.InRange(bomb.Length, 1, 2 * 1024 * 1024);

        var job = await StartAsync(host, north, dryRun: false, "orders.xlsx", bomb);
        var end = await host.WaitForJobAsync("ada", "customers", job, ["failed"]);

        Assert.Equal("The file is too large when unpacked.", end.GetProperty("message").GetString());
        await Eventually.TrueAsync(() => Directory.GetFiles(Path.Combine(host.Folder, "files")).Length == 0, what: "the file to be deleted");
        // The host still works.
        Assert.Equal(HttpStatusCode.OK, (await host.RunAsync("ada", "customers", "account.list", new { })).Status);
    }

    [Fact]
    public async Task An_approver_of_another_account_is_refused_one_of_the_starter_is_passed_over_and_a_refusal_ends_the_job()
    {
        var environment = await mirage.EnvironmentAsync();
        await using var host = await SampleHost.StartAsync(postgres, environment);
        // Before anybody was asked for, so that no decision is remembered. The next reset removes these again.
        await environment.GrantAsync("ada", "customers", "Order Approver");
        await environment.GrantAsync("cleo", "customers", "Order Approver");
        var north = await AccountAsync(host, "Fernhollow North");

        var job = await StartAsync(host, north, dryRun: false, "orders.csv", Csv("SO-5001;1"));
        var waiting = await host.WaitForJobAsync("ada", "customers", job, ["waiting"]);
        // Cleo approves imports of her own account only: she neither sees this job nor answers it.
        Assert.Equal("403 denied", (await host.JobAsync("cleo", "customers", job)).Outcome);
        Assert.Equal("403 denied", (await host.InputAsync("cleo", "customers", job, new { accepted = true })).Outcome);
        var version = waiting.GetProperty("version").GetInt32();
        await host.SendInputAsync("ada", "customers", job, new { accepted = true });
        waiting = await host.PollJobAsync("ada", "customers", job,
            state => state.GetProperty("version").GetInt32() > version && state.GetProperty("state").GetString() == "waiting", "to wait again after ada");
        Assert.Empty(await OrdersAsync(host, "SO-5001"));
        await host.SendInputAsync("bram", "customers", job, new { accepted = false, comment = "not now" });
        var end = await host.WaitForJobAsync("ada", "customers", job, ["failed"]);
        Assert.Equal("The import was not approved.", end.GetProperty("message").GetString());
        Assert.Empty(await OrdersAsync(host, "SO-5001"));
    }

    private static byte[] Csv(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");

    private static async Task<Guid> AccountAsync(SampleHost host, string name)
    {
        var list = await host.RunAsync("ada", "customers", "account.list", new { });
        Assert.True(list.Status == HttpStatusCode.OK, list.Text);
        return list.Json.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("name").GetString() == name).GetProperty("accountid").GetGuid();
    }

    private static async Task<string> StartAsync(SampleHost host, Guid account, bool dryRun, string name, byte[] content)
    {
        var started = await host.StartJobAsync("ada", "customers", "orders.import", new { accountId = account, dryRun }, (name, content));
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Text);
        return started.Json.GetProperty("id").GetString()!;
    }

    private static (int Imported, int Rejected) Result(JsonElement job) =>
        (job.GetProperty("result").GetProperty("imported").GetInt32(), job.GetProperty("result").GetProperty("rejected").GetInt32());

    private static Task<List<JsonElement>> OrdersAsync(SampleHost host, string number) =>
        host.RowsAsync($"smp_orders?$filter=smp_number eq '{number}'&$select=smp_number,smp_total,_smp_accountid_value");
}
