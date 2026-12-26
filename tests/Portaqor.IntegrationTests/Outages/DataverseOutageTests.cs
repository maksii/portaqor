using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Tether;
using Portaqor.IntegrationTests.EndToEnd;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Tether;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.EndToEnd.DeskWorld;

namespace Portaqor.IntegrationTests.Outages;

/// <summary>Dataverse refuses, throttles, answers too late or not to the end, while two instances serve pages, jobs and events.</summary>
public sealed class DataverseOutageTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A job tries for more than a minute before it gives up its place, and Dataverse can return at any time of that.</summary>
    [Fact]
    public async Task A_job_that_gets_no_answer_never_waits_for_a_minute_between_two_attempts()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await ClientTests.WarmAsync(time);
        List<DateTimeOffset> asked = [];
        world.Dataverse.Faults.Add(Fault.DropBefore(), _ =>
        {
            lock (asked) asked.Add(time.GetUtcNow());
            return true;
        });

        var read = ClientTests.ReadAsync(world, world.Call(kind: CallKind.Job));
        await Eventually.TrueAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return read.IsCompleted;
        }, TimeSpan.FromSeconds(60), "the end of the attempts");

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => read)).Code);
        lock (asked)
        {
            Assert.Equal(6, asked.Count);
            Assert.All(asked.Zip(asked.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, TimeSpan.Zero, TimeSpan.FromSeconds(45)));
        }
    }

    [Fact]
    public async Task A_page_that_answers_or_cancels_a_job_is_not_held_open_by_a_Dataverse_that_says_nothing()
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = { ["Portaqor:Limits:Duration"] = "00:00:03" } });
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false }, file: ("orders.csv", "SO-7200;1"u8.ToArray()));
        await world.WaitForJobAsync(Ada, job, "waiting");
        // Another instance knows nobody yet, so it has to ask Dataverse who may do what.
        var second = await world.AddInstanceAsync(settings: ("Portaqor:Limits:Duration", "00:00:03"));
        world.Dataverse.Faults.Add(Fault.Delay(TimeSpan.FromMinutes(5)), _ => true);

        Func<Task<PageAnswer>>[] calls =
        [
            () => world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } }, on: second),
            () => world.TellJobAsync(Ada, job, "cancel", new { }, on: second),
            () => world.JobAsync(Ada, job, on: second),
            async () => await PageAnswer.ReadAsync(await world.Client(Ada, on: second).GetAsync(new Uri("/v1/customers/jobs", UriKind.Relative), Token)),
        ];
        foreach (var call in calls)
        {
            var answer = await call().WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Equal(("503 unavailable", true), (answer.Outcome, answer.RetryAfter is not null));
        }

        world.Dataverse.Faults.Clear();
        await world.WaitForJobAsync(Ada, job, "waiting");
    }

    [Fact]
    public async Task A_table_definition_that_Dataverse_never_sends_is_asked_for_again_for_later_callers()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await TetherWorld.StartAsync(time: time);
        var tables = world.Get<ITableCatalog>();
        var lost = new TaskCompletionSource();
        world.Dataverse.Faults.Next(Fault.Until(lost.Task));
        var first = tables.FindAsync(world.Environment, "account", Token).AsTask();
        await Eventually.TrueAsync(() => world.Dataverse.Requests.Count == 1);
        time.Advance(TimeSpan.FromSeconds(31));

        Assert.NotNull(await tables.FindAsync(world.Environment, "account", Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Token));

        lost.SetResult();
        await first;
    }

    [Theory]
    [InlineData("refusing")]
    [InlineData("throttling")]
    [InlineData("answers cut in the middle")]
    // Every call waits for its time limit.
    [InlineData("too slow", Explicit = true)]
    public async Task Dataverse_away_and_back_loses_nothing_that_was_accepted(string how)
    {
        await using var world = await StartAsync(postgres, new DeskOptions { Settings = OutageDesk.ManyCalls() });
        var second = await world.AddInstanceAsync();
        Product[] both = [world.First, second];
        await using var page = await world.OpenAsync(Ada, cases: [OfAda], on: second);
        var job = await world.StartJobAsync(Ada, "orders.import", new { accountId = North, dryRun = false },
            file: ("orders.csv", Encoding.UTF8.GetBytes("SO-7001;1.50\nSO-7002;2")));
        await world.WaitForJobAsync(Ada, job, "waiting");
        foreach (var instance in both) Assert.Equal(200, (await world.ReadCaseAsync(instance)).Status);

        var faults = world.Dataverse.Faults;
        switch (how)
        {
            case "refusing": world.Dataverse.Available = false; break;
            case "throttling": faults.Add(Fault.Throttled(TimeSpan.FromSeconds(5)), _ => true); break;
            case "too slow": faults.Add(Fault.Delay(TimeSpan.FromMinutes(5)), _ => true); break;
            default: faults.Add(Fault.BrokenJson(), _ => true); break;
        }

        var outage = Stopwatch.StartNew();
        // What Portaqor can accept without Dataverse, it accepts: an approval and events of another system. Nothing of them may be lost.
        var approval = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
        var shipped = await world.ShipAsync("SO-7100", second);
        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: approval {approval.Outcome}, event {shipped.Status}.");
        Assert.Equal((202, false), shipped);
        foreach (var instance in both)
        {
            var watch = Stopwatch.StartNew();
            var read = await world.ReadCaseAsync(instance);
            var readAfter = watch.Elapsed;
            var write = await world.RunAsync(Ada, "case.create", new { title = "While away", description = "" }, on: instance);
            var status = await world.AskStatusAsync(instance);
            var health = await OutageDesk.HealthAsync(instance);
            TestContext.Current.TestOutputHelper!.WriteLine(
                $"{how}: read {read.Outcome} ({read.RetryAfter}), write {write.Outcome} ({write.RetryAfter}), public {status.Outcome}, health {health.Status} {health.Body}, the read after {readAfter.TotalSeconds:0.0} s, all after {watch.Elapsed.TotalSeconds:0.0} s.");
            Assert.Equal(("503 unavailable", true), (read.Outcome, read.RetryAfter is not null));
            // A create may have arrived when its answer did not, so the page is not told to send it again. 429 says that nothing happened.
            Assert.Equal("503 unavailable", write.Outcome);
            if (how == "throttling") Assert.NotNull(write.RetryAfter);
            // A custom rule that waits for Dataverse longer than its own 5 seconds counts as refused.
            Assert.Contains(status.Outcome, how is "throttling" or "too slow" ? ["503 unavailable", "403 denied"] : (string[])["503 unavailable"]);
            // Throttling is an answer: Dataverse is there.
            Assert.Equal(how == "throttling" ? 200 : 503, health.Status);
            Assert.Equal(200, (await OutageDesk.HealthAsync(instance, "ready")).Status);
        }

        // Some time in which a job that counts failures would use up its attempts.
        await Task.Delay(TimeSpan.FromSeconds(12), Token);
        var during = await world.JobAsync(Ada, job);
        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: the job during the outage: {during.Outcome} {during.Text}");

        world.Dataverse.Available = true;
        faults.Clear();
        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: away for {outage.Elapsed.TotalSeconds:0.0} s.");
        var back = Stopwatch.StartNew();
        var limit = TimeSpan.FromMinutes(1);
        async Task ReachedAsync(string what) =>
            TestContext.Current.TestOutputHelper!.WriteLine($"{how}: {what} {back.Elapsed.TotalSeconds:0.0} s after the return.\n{await world.JobsAsync()}");
        foreach (var instance in both) await Eventually.PassesAsync(async () => Assert.Equal(200, (await world.CreateCaseAsync("Back", instance)).Status), limit);
        await ReachedAsync("pages write again");
        if (approval.Status >= 300)
        {
            var again = await world.TellJobAsync(Bram, job, "input", new { name = "approval", value = new { accepted = true } });
            Assert.True(again.Status < 300, again.Text);
        }

        // A request that is never answered ends after its limit of 125 seconds, and its job tries again within 54 seconds. Pages do not wait for it.
        var jobsWithin = how == "too slow" ? TimeSpan.FromSeconds(180) : limit;
        await ReachedAsync("approved");
        try
        {
            foreach (var number in (string[])["SO-7001", "SO-7002", "SO-7100"]) await world.ShippedAsync(number, jobsWithin);
            await Eventually.PassesAsync(async () => Assert.Equal("succeeded", (await world.JobAsync(Ada, job)).Json.GetProperty("state").GetString()), jobsWithin);
        }
        finally
        {
            await ReachedAsync("jobs done or given up");
        }

        // A stream lives at most 200 seconds. A longer outage ends it, and the page opens the next one where it was.
        await using var reopened = page.HasEnded ? await world.OpenAsync(Ada, cases: [OfAda], on: second, after: page.Position) : null;
        var open = reopened ?? page;
        var seen = open.Events.Count;
        Assert.Equal(200, (await world.ChangeCaseAsync("After")).Status);
        await open.UntilAsync(() => open.Events.Skip(seen).Any(received => received.Event == "changed"), "the change after the return", limit);
        await Eventually.TrueAsync(() => world.Receiver.Requests.Count > 0, limit, "the webhook");
        foreach (var instance in both) await Eventually.PassesAsync(async () => Assert.Equal(200, (await OutageDesk.HealthAsync(instance)).Status), limit);
        TestContext.Current.TestOutputHelper!.WriteLine($"{how}: everything went on {back.Elapsed.TotalSeconds:0.0} s after the return.");
        Assert.True(back.Elapsed < jobsWithin, $"{back.Elapsed}");
        Assert.Equal(1, world.Erp.Effects);
        Assert.Equal(0L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE failures > 0 OR state IN ('failed', 'cancelled')"));
    }
}
