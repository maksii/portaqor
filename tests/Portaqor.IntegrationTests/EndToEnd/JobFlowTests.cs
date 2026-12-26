using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>The import of orders: a page starts it with a file, somebody else approves it, and pages follow it.</summary>
public sealed class JobFlowTests(PostgresFixture postgres)
{
    private static (string, byte[]) File(int orders) =>
        ("orders.csv", Encoding.UTF8.GetBytes(string.Join('\n', [.. Enumerable.Range(1, orders).Select(number => $"SO-{5000 + number};{number}.50"), "no number", "SO-9999;much"])));

    private static Task<Guid> StartAsync(DeskWorld world, int orders = 25) => world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: File(orders));

    private static int Imported(DeskWorld world) => world.Dataverse.Rows("smp_order").Count(row => ((string)row["smp_number"]!).StartsWith("SO-5", StringComparison.Ordinal));

    [Fact]
    public async Task An_import_waits_for_approval_and_the_page_sees_its_progress()
    {
        await using var world = await DeskWorld.StartAsync(postgres);
        var second = await world.AddInstanceAsync();
        Assert.Equal("403 denied", (await world.TellJobAsync(Bram, Guid.NewGuid(), "cancel", new { })).Outcome);

        var job = await StartAsync(world);
        await using var page = await world.OpenAsync(Ada, jobs: [job]);
        await using var approver = await world.OpenAsync(Bram, jobs: [job], on: second);
        await using var stranger = await world.OpenAsync(Cleo, jobs: [job]);
        Assert.Equal("""{"refused":[0]}""", stranger.Events[0].Data);
        await world.WaitForJobAsync(Bram, job, "waiting");
        Assert.Equal("approval", (await world.JobAsync(Bram, job)).Json.GetProperty("waitingFor").GetString());
        Assert.Equal("403 denied", (await world.JobAsync(Cleo, job)).Outcome);
        // Nobody approves his own import, and nobody else's by chance.
        foreach (var contact in (Guid[])[Ada, Cleo]) Assert.Equal("403 denied", (await world.TellJobAsync(contact, job, "input", new { name = "approval", value = new { accepted = true } })).Outcome);
        Assert.Equal(0, Imported(world));

        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true, comment = "Fine" } });
        Assert.True(approved.Status is 200 or 202 or 204, approved.Text);

        foreach (var stream in new[] { page, approver }) await stream.UntilAsync(() => stream.Events.Any(received => received.Event == "job" && received.Text("state") == "partly_succeeded" || received.Event == "job" && received.Text("state") == "succeeded"), "end of the job");
        var end = (await world.JobAsync(Ada, job)).Json;
        Assert.Equal((25, 2), (end.GetProperty("result").GetProperty("imported").GetInt32(), end.GetProperty("result").GetProperty("rejected").GetInt32()));
        Assert.Equal("25 of 25 orders", end.GetProperty("step").GetString());
        Assert.Equal(25, Imported(world));
        // One call for each batch, and nothing is left of the file.
        Assert.Equal((3, 3), (world.Erp.Requests.Count, world.Erp.Effects));
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file WHERE delete_after > now()"));
        // A page that only comes back later sees the same.
        Assert.Contains($"{job}", (await PageCalls.PageAnswer.ReadAsync(await world.Client(Ada).GetAsync(new Uri("/v1/customers/jobs", UriKind.Relative), TestContext.Current.CancellationToken))).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_and_a_cancelled_import_write_nothing()
    {
        await using var world = await DeskWorld.StartAsync(postgres);
        var refused = await StartAsync(world);
        var cancelled = await StartAsync(world);
        foreach (var job in new[] { refused, cancelled }) await world.WaitForJobAsync(Ada, job, "waiting");

        await world.TellJobAsync(Bram, refused, "input", new { name = "approval", value = new { accepted = false } });
        Assert.Equal("403 denied", (await world.TellJobAsync(Bram, cancelled, "cancel", new { })).Outcome);
        await world.TellJobAsync(Ada, cancelled, "cancel", new { });

        await world.WaitForJobAsync(Ada, refused, "failed");
        await world.WaitForJobAsync(Ada, cancelled, "cancelled");
        Assert.Equal("The import was not approved.", (await world.JobAsync(Ada, refused)).Json.GetProperty("message").GetString());
        Assert.Equal("409 conflict", (await world.TellJobAsync(Bram, cancelled, "input", new { name = "approval", value = new { accepted = true } })).Outcome);
        Assert.Equal((0, 0), (Imported(world), world.Erp.Requests.Count));
        await Eventually.PassesAsync(async () => Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.temporary_file")));
    }

    /// <summary>The first worker dies while the ERP system is still answering its second batch.</summary>
    [Fact]
    public async Task Another_instance_finishes_the_import_of_one_that_was_killed()
    {
        await using var world = await DeskWorld.StartAsync(postgres, new DeskOptions { Settings = { ["Portaqor:Workers:Roles:0"] = "Api" } });
        var hold = new TaskCompletionSource();
        world.Erp.Script.Next(Reply.Normal(), Reply.Until(hold.Task));
        var job = await StartAsync(world);
        await using var page = await world.OpenAsync(Ada, jobs: [job]);

        await using var first = await StartWorkerAsync(world);
        await world.WaitForJobAsync(Ada, job, "waiting");
        await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        await Eventually.TrueAsync(() => world.Erp.Requests.Count == 2, TimeSpan.FromSeconds(20));
        await using var second = await StartWorkerAsync(world);
        await first.KillAsync();
        hold.SetResult();

        await page.UntilAsync(() => page.Events.Any(received => received.Event == "job" && received.Text("state") == "succeeded"), "end of the job", TimeSpan.FromSeconds(30));
        Assert.Equal(25, Imported(world));
        // The second batch was sent again with the same key, so the ERP system did it once. The first one was finished and not repeated.
        Assert.Equal((4, 3), (world.Erp.Requests.Count, world.Erp.Effects));
        Assert.Equal(3, world.Erp.Requests.Select(request => request.Headers["Idempotency-Key"]).Distinct().Count());
        Assert.Equal(world.Erp.Requests[1].Headers["Idempotency-Key"], world.Erp.Requests[2].Headers["Idempotency-Key"]);
    }

    /// <summary>Time runs twenty times faster for the product, so that a minute passes in three seconds.</summary>
    [Fact]
    public async Task A_lost_role_ends_the_stream_and_the_running_job()
    {
        await using var world = await DeskWorld.StartAsync(postgres, new DeskOptions { Faster = 20 });
        var hold = new TaskCompletionSource();
        world.Erp.Script.Always(Reply.Until(hold.Task));
        var job = await StartAsync(world);
        await world.WaitForJobAsync(Ada, job, "waiting");
        await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        await Eventually.TrueAsync(() => world.Erp.Requests.Count == 1);
        // The case of Bram, which she only sees because of her role.
        await using var page = await world.OpenAsync(Ada, cases: [OfBram]);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        world.TakeRole(Ada, "Case Manager");
        world.TakeRole(Ada, "Order Desk");

        await page.UntilAsync(() => page.HasEnded, "end of the stream");
        await Eventually.PassesAsync(async () => Assert.Equal("denied", await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", job)));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(60.0 / 20 + 1));
        Assert.Equal("""end {"reason":"permission"}""", page.Events[^1].ToString());
        Assert.Equal("403 denied", (await world.RunAsync(Ada, "case.read", new { id = OfBram })).Outcome);
        hold.SetResult();
        // The first batch was on its way. Nothing came after it.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal((ServiceDesk.BatchSize, 1), (Imported(world), world.Erp.Requests.Count));
    }

    /// <summary>
    /// The backup was made while an import waited and a webhook had not arrived. Then all that was done. After the restore the database believes that it still
    /// has to be done, and in the meantime a schedule was due several times.
    /// </summary>
    [Fact]
    public async Task After_a_restore_nothing_runs_again_until_staff_release_it()
    {
        await using var world = await DeskWorld.StartAsync(postgres);
        world.Receiver.Script.Always(Reply.Status(500));
        var job = await StartAsync(world);
        await world.WaitForJobAsync(Ada, job, "waiting");
        await UpdateCaseAsync("Changed before the backup", world.First);
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count == 1);
        await world.First.StopAsync();
        var stopped = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var restored = await world.CopyDatabaseAsync();

        world.Receiver.Script.Clear();
        var original = await world.AddInstanceAsync();
        await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } }, original);
        await world.WaitForJobAsync(Ada, job, "succeeded", original);
        await world.ScalarAsync<int>("UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count == 2);
        await original.StopAsync();
        Assert.Equal((3, 25), (world.Erp.Requests.Count, Imported(world)));

        world.Dataverse.Update("smp_order", FirstOrder, new { smp_status = (int)OrderStatus.Shipped });
        var paused = await world.AddInstanceAsync(restored, ("Portaqor:Paused", "true"));
        await using var source = NpgsqlDataSource.Create(restored);
        var writes = world.Dataverse.Requests.Writes.Count;
        // Pages read as usual, and an answer to the waiting job is kept.
        Assert.Equal(200, (await world.RunAsync(Ada, "case.read", new { id = OfAda }, on: paused)).Status);
        var approved = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } }, paused);
        Assert.True(approved.Status < 300, approved.Text);
        for (var due = 0; due < 5; due++)
        {
            await ExecuteAsync("UPDATE portaqor.schedule SET next_due_at = now() - interval '1 hour'; UPDATE portaqor.job SET run_after = now() WHERE state = 'queued'");
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }

        Assert.Equal((3, 2, writes), (world.Erp.Requests.Count, world.Receiver.Requests.Count, world.Dataverse.Requests.Writes.Count));
        var (_, list) = await paused.RunAsync("work", "list");
        foreach (var type in (string[])["orders.import", "webhook:erp"]) Assert.Contains(type, list, StringComparison.Ordinal);

        // Staff let the webhook go again, which its receiver knows by its ID, and end the import.
        Assert.Equal(0, (await paused.RunAsync("work", "release", "--site", "customers", "--type", "webhook:erp")).Code);
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count == 3);
        Assert.Single(world.Receiver.Requests.Select(request => request.Headers["webhook-id"]).Distinct());
        // The paused service has taken a new import meanwhile. A discard reaches only what came with the backup.
        var accepted = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: File(25), host: paused.Url);
        Assert.Equal(0, (await paused.RunAsync("work", "discard", "--site", "customers", "--type", "orders.import", "--before", stopped)).Code);
        Assert.Equal("queued", (await world.JobAsync(Ada, accepted, paused)).Json.GetProperty("state").GetString());
        Assert.Equal("discarded_after_restore", (await world.JobAsync(Ada, job, paused)).Json.GetProperty("code").GetString());
        Assert.Equal((3, writes), (world.Erp.Requests.Count, world.Dataverse.Requests.Writes.Count));

        async Task UpdateCaseAsync(string title, Product on)
        {
            var version = (await world.RunAsync(Ada, "case.read", new { id = OfAda }, on: on)).Json.GetProperty("@version").GetString();
            Assert.Equal(200, (await world.RunAsync(Ada, "case.update", new { caseId = OfAda, title, description = "", version }, on: on)).Status);
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = source.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The same product and consumer as a program of its own, with the settings of this test and only as a worker.</summary>
    private static async Task<ProductProcess> StartWorkerAsync(DeskWorld world)
    {
        var settings = world.First.Services.GetRequiredService<IConfiguration>().AsEnumerable().Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        settings.Remove("urls");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        settings["Portaqor:Workers:Roles:0"] = "Worker";
        // The program has no staff page.
        foreach (var key in settings.Keys.Where(key => key.StartsWith("Portaqor:Admin", StringComparison.Ordinal)).ToList()) settings.Remove(key);
        settings["JobHost:Consumer"] = "ServiceDesk";
        settings["JobHost:ShortTimes"] = "true";
        settings["JobHost:PagesToken"] = world.Dataverse.Token("pages");
        settings["JobHost:JobsToken"] = world.Dataverse.Token("jobs");
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var worker = await ProductProcess.StartAsync(Repository.PathOf("tests", "Portaqor.IntegrationTests", "Traverse", "JobHost", "bin", output.Parent!.Name, output.Name, "Portaqor.JobHost.dll"), settings);
        await worker.WaitUntilReadyAsync();
        return worker;
    }
}
