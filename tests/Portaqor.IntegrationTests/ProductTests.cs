using System.Diagnostics;
using System.Net;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.Traverse;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests;

public sealed class ProductTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_instances_run_on_one_database()
    {
        await using var first = await Product.StartAsync(postgres, _ => { });
        await using var second = await first.StartAnotherAsync();

        foreach (var product in new[] { first, second })
        {
            using var client = product.Client();
            using var answer = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Token);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        Assert.NotEqual(first.Url, second.Url);
        Assert.Equal(first.Database, second.Database);
    }

    [Fact]
    public async Task A_command_runs_without_a_start()
    {
        await using var product = await Product.BuildAsync(postgres, _ => { });

        var (code, output) = await product.RunAsync("nonsense");

        Assert.Equal(CommandLine.UsageError, code);
        Assert.Contains("'nonsense' is not a command.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_asks_every_module_and_names_everything_that_is_wrong()
    {
        await using var good = await Product.BuildAsync(postgres, _ => { });
        await using var wrong = await Product.BuildAsync(postgres, p => p.Operation<Order, None>("order.save").OnRecord("smp_order", order => order.Id, Privilege.Write)
            .Allow(Rule.Baseline()).Writes("smp_total").Handle((_, _, _) => Task.FromResult(None.Value)), new() { Database = await postgres.CreateDatabaseAsync() });

        Assert.Equal((0, "Everything is in order."), Last(await good.RunAsync("check")));

        // Everything answers, but every rule on table permissions refuses.
        await using var other = await Product.BuildAsync(postgres, _ => { }, new()
        {
            Settings = new Dictionary<string, string?> { ["Portaqor:Sites:customers:PermissionModel"] = "Enhanced" },
        });
        var warned = await other.RunAsync("check");
        Assert.Equal(0, warned.Code);
        Assert.Contains("warning: main: The site 'customers': The baseline is refused: PermissionModel is Enhanced", warned.Output, StringComparison.Ordinal);

        var (code, output) = await wrong.RunAsync("check");
        Assert.Equal(1, code);
        Assert.Contains("error: The database has no schema for Portaqor.", output, StringComparison.Ordinal);
        Assert.Contains("smp_order", output, StringComparison.Ordinal);

        static (int, string) Last((int Code, string Output) result) => (result.Code, result.Output.TrimEnd().Split(Environment.NewLine)[^1]);
    }

    [Fact]
    public async Task A_stopped_service_hands_its_jobs_to_the_other_instance_at_once()
    {
        var firstRuns = 0;
        var settings = JobCaller.Settings("test");
        settings["Portaqor:Workers:Count"] = "8";
        await using var first = await Product.StartAsync(postgres, p =>
        {
            JobCaller.Register(p, "test", "customers");
            p.Job<Order, None>("long").WithoutRecord("test").Allow(Rule.Systems()).Handle(async (context, _, cancellationToken) =>
            {
                if (context.Attempt > 1) return None.Value;
                Interlocked.Increment(ref firstRuns);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return None.Value;
            });
        }, new() { Settings = settings });
        using var test = new Storage.TestDatabase(first.Database);
        for (var i = 0; i < 8; i++)
        {
            await test.ExecuteAsync("""
                INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, reference, input)
                VALUES (gen_random_uuid(), 'main', 'customers', 'long', 1, 'system', 'test', 'R-1', '{"id":"0a000000-0000-4000-8000-000000000001"}')
                """);
        }

        await Eventually.TrueAsync(() => Volatile.Read(ref firstRuns) == 8, TimeSpan.FromSeconds(30));
        await using var second = await first.StartAnotherAsync();
        var started = Stopwatch.GetTimestamp();
        await first.StopAsync();

        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(30));
        // The lease of a lost instance lasts for a minute.
        await Eventually.TrueAsync(async () => await test.ScalarAsync("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'") is 8L, TimeSpan.FromSeconds(30));
        Assert.Equal(8, firstRuns);
        Assert.Equal(1L, await test.ScalarAsync("SELECT count(*) FROM portaqor.instance WHERE stopped_at IS NOT NULL"));
    }

    private sealed record Order(Guid Id);
}
