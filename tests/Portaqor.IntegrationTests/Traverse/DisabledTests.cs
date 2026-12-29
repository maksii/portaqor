using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary><c>Portaqor:Disabled</c>: what a page, a system and an operator see, and what happens to jobs that are stored already.</summary>
public sealed partial class DisabledTests(PostgresFixture postgres)
{
    private const string Key = "a-key-of-the-shop-with-32-characters";

    private static readonly Guid Ada = Guid.NewGuid();

    private readonly ConcurrentQueue<string> _ran = new();

    private static Dictionary<string, string?> Off(params string[] names) =>
        names.Select((name, index) => ($"Portaqor:Disabled:{index}", (string?)name)).ToDictionary(entry => entry.Item1, entry => entry.Item2);

    [Fact]
    public async Task What_is_switched_off_answers_like_a_name_that_nobody_registered()
    {
        var settings = Off("order.pay", "order.export", "order.files");
        settings["Portaqor:Services:erp:Url"] = "https://erp.example.com";
        settings["Portaqor:Callers:shop:KeyHashes"] = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Key)));
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.Service("erp", ServiceSignIn.None());
            // Its table does not exist here, which is a reason to switch it off.
            p.Operation<Note, Answer>("order.pay").OnRecord("smp_payment", _ => Guid.NewGuid(), Privilege.Read).Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(new Answer("paid")));
            p.Operation<Note, Answer>("order.read").WithoutRecord("test").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(new Answer("read")));
            p.Operation<Note, Answer>("order.start").WithoutRecord("test").Allow(Rule.SignedIn())
                .Handle(async (context, input, stop) => new Answer((await context.Jobs.StartAsync("order.export", input, stop)).ToString()));
            p.Job<Note, Answer>("order.export").WithoutRecord("test").Allow(Rule.Any(Rule.SignedIn(), Rule.Systems())).StartableByPages().Handle((_, _, _) => Task.FromResult(new Answer("done")));
            p.Files("order.files", "smp_file").Can(FileActions.List).Allow(Rule.Baseline()).Notes(Rule.Baseline());
            p.Schedule("nightly", "0 1 * * *", "Europe/Kyiv").OnSites("customers").Starts("order.export", new Note("night"));
            p.Caller("shop", CallerSignIn.ApiKey("X-Key")).OnSites("customers").Event<Note>("exported").EventIdHeader("X-Id").Starts("order.export");
        }, new ProductOptions { Settings = settings, Prepare = site => site.Dataverse.Add("contact", Ada, new { fullname = "Ada" }) });

        foreach (var token in new[] { product.Site.Portal.Token(Ada), null })
        {
            foreach (var kind in new[] { "operations", "jobs" })
            {
                var unknown = await AskAsync($"{kind}/order.nothing");
                foreach (var name in new[] { "order.pay", "order.export", "order.files.list", "order.files" }) Assert.Equal(unknown, await AskAsync($"{kind}/{name}"));
                Assert.Equal(token is null ? 401 : 403, unknown.Status);
            }

            async Task<(int Status, string Body)> AskAsync(string path)
            {
                var answer = await new PageCall(product.Url, "customers", product.Site.Portal.Url, token, path, new Note("x")).SendAsync();
                return (answer.Status, WithoutReference(answer.Text));
            }
        }

        Assert.Equal(200, (await new PageCall(product.Url, "customers", product.Site.Portal.Url, product.Site.Portal.Token(Ada), "operations/order.read", new Note("x")).SendAsync()).Status);
        // A mistake of the host, which its log explains. The page learns nothing about it.
        Assert.Equal(500,
            (await new PageCall(product.Url, "customers", product.Site.Portal.Url, product.Site.Portal.Token(Ada), "operations/order.start", new Note("x")).SendAsync()).Status);
        Assert.Contains("The job 'order.export' is switched off in Portaqor:Disabled.", product.Logs.ToString(), StringComparison.Ordinal);

        Assert.Equal(await EventAsync("nothing"), await EventAsync("exported"));
        Assert.Equal(0, await CountAsync());

        var (code, output) = await product.RunAsync("check");
        Assert.Equal(0, code);
        Assert.Contains(
            "note: Portaqor:Disabled switches off: files order.files, job order.export, operation order.pay, caller shop, event exported, schedule nightly.", output, StringComparison.Ordinal);

        async Task<(HttpStatusCode Status, string Body)> EventAsync(string name)
        {
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(product.Url, $"/v1/hooks/shop/{name}")) { Content = new StringContent("""{"text":"x"}""", Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Key", Key);
            request.Headers.Add("X-Id", "1");
            using var answer = await client.SendAsync(request, JobLab.Token);
            Assert.False(answer.IsSuccessStatusCode);
            return (answer.StatusCode, WithoutReference(await answer.Content.ReadAsStringAsync(JobLab.Token)));
        }

        async Task<long> CountAsync()
        {
            await using var source = Npgsql.NpgsqlDataSource.Create(product.Database);
            await using var command = source.CreateCommand("SELECT (SELECT count(*) FROM portaqor.job) + (SELECT count(*) FROM portaqor.schedule)");
            return (long)(await command.ExecuteScalarAsync(JobLab.Token))!;
        }

        static string WithoutReference(string body) => ReferencePattern().Replace(body, "");
    }

    [GeneratedRegex("\"reference\":\"[^\"]*\"")]
    private static partial Regex ReferencePattern();

    [Fact]
    public async Task Stored_jobs_wait_without_a_share_of_any_limit_and_go_on_when_the_type_is_back()
    {
        await using var lab = await CreateAsync();
        var before = lab.Add();
        var queued = await before.Call(Ada).Jobs.StartAsync("export", new Note("queued"), JobLab.Token);
        var visitor = await before.StartJobAsync("export", new Note("visitor"), before.Call(key: [1]), start => start with { PublicStart = true });

        var limits = new Dictionary<string, string?>(Off("export")) { ["Portaqor:Workers:UnfinishedPerContact"] = "1", ["Portaqor:Workers:UnfinishedPublicPerSite"] = "1" };
        var off = await lab.StartAsync(new JobInstanceOptions { Settings = limits });
        // Neither person is kept from other work by jobs that only an operator can end.
        await lab.WaitForAsync(await off.Call(Ada).Jobs.StartAsync("other", new Note("contact"), JobLab.Token), "succeeded");
        await lab.WaitForAsync(await off.StartJobAsync("other", new Note("anonymous"), off.Call(key: [2]), start => start with { PublicStart = true, CheckLimit = true }), "succeeded");
        Assert.Equal(["queued", "queued"], await lab.ListAsync("SELECT state FROM portaqor.job WHERE job_type = 'export'"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.Call(Ada).Jobs.StartAsync("export", new Note("new"), JobLab.Token));
        Assert.Equal(ErrorCode.Denied, (await Assert.ThrowsAsync<PortaqorException>(() => off.Call(Ada).Jobs.CancelAsync(queued, JobLab.Token))).Code);
        await off.StopAsync();

        // The key of OneAtATime stays with the waiting job, so nobody gets a second one meanwhile or afterwards.
        Assert.Equal(queued, await before.Call(Ada).Jobs.StartAsync("export", new Note("queued"), JobLab.Token));
        await lab.StartAsync();
        await lab.WaitForAsync(queued, "succeeded");
        await lab.WaitForAsync(visitor, "succeeded");
        Assert.Equal(["ended queued", "ended visitor", "ran queued", "ran visitor"], await EndsAsync(4));
    }

    [Fact]
    public async Task The_data_of_a_job_goes_in_time_and_its_end_is_cleaned_up_while_the_type_is_off()
    {
        await using var lab = await CreateAsync();
        var on = await lab.StartAsync();
        var done = await on.Call(Ada).Jobs.StartAsync("export", new Note("done"), JobLab.Token);
        await lab.WaitForAsync(done, "succeeded");
        await EndsAsync(2);
        await on.StopAsync();
        var waiting = await lab.Add().Call(Ada).Jobs.StartAsync("export", new Note("waits"), JobLab.Token);

        var off = await lab.StartAsync(new JobInstanceOptions { Settings = Off("export") });
        // Staff can end it, because their page does not ask the rules of the job.
        var work = off.Units.Begin();
        off.Services.GetRequiredService<IJobControl>().Cancel(work, waiting, "staff:1");
        await work.CommitAsync(JobLab.Token);
        await lab.WaitForAsync(waiting, "cancelled");
        Assert.Equal(["ended done", "ended waits", "ran done"], await EndsAsync(3));

        await Eventually.PassesAsync(async () => Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NULL")));
        await lab.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() - interval '11 minutes'");
        await off.Services.GetServices<IRetentionTask>().OfType<JobDataSweep>().Single().RunBatchAsync(JobLab.Token);
        Assert.Equal(["-", "-"], await lab.ListAsync("SELECT input::text FROM portaqor.job WHERE job_type = 'export'"));
    }

    [Fact]
    public async Task The_notice_about_waiting_jobs_says_that_their_type_is_off()
    {
        await using var lab = await CreateAsync();
        await lab.Add().Call(Ada).Jobs.StartAsync("export", new Note("queued"), JobLab.Token);

        var off = await lab.StartAsync(new JobInstanceOptions { Settings = Off("export") });

        await Eventually.PassesAsync(() =>
        {
            Assert.Contains(off.Services.GetRequiredService<Notices>().Current, notice =>
                notice.Text.Contains("export version 1", StringComparison.Ordinal) && notice.Text.EndsWith("Portaqor:Disabled switches this job off.", StringComparison.Ordinal));
            return Task.CompletedTask;
        });
    }

    /// <summary>A lab writes no rows of instances.</summary>
    private async Task<JobLab> CreateAsync()
    {
        var lab = await JobLab.CreateAsync(postgres, Register);
        await lab.ExecuteAsync("INSERT INTO portaqor.instance (id, name, version, roles, ended_types) VALUES (gen_random_uuid(), 'new', '1.1.2', '{Worker}', '{export}')");
        return lab;
    }

    private void Register(PortaqorBuilder p)
    {
        var limits = new PublicLimits(16, 10, 5, 10);
        p.Job<Note, Answer>("export").WithoutRecord("test").Allow(Rule.Custom<QueueTests.Evaluator>()).Public(limits, input => input.Text).StartableByPages()
            .OneAtATime(input => input.Text).DiscardData()
            .OnEnded((_, input, _) =>
            {
                _ran.Enqueue($"ended {input.Text}");
                return Task.CompletedTask;
            })
            .Handle((_, input, _) =>
            {
                _ran.Enqueue($"ran {input.Text}");
                return Task.FromResult(new Answer("done"));
            });
        p.Job<Note, Answer>("other").WithoutRecord("test").Allow(Rule.Custom<QueueTests.Evaluator>()).Public(limits, input => input.Text).StartableByPages()
            .Handle((_, _, _) => Task.FromResult(new Answer("done")));
    }

    private async Task<List<string>> EndsAsync(int count)
    {
        await Eventually.PassesAsync(() =>
        {
            Assert.Equal(count, _ran.Count);
            return Task.CompletedTask;
        });
        return [.. _ran.Order(StringComparer.Ordinal)];
    }
}
