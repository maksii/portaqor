using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>What the handler of an accepted event gets, and what happens when it fails.</summary>
public sealed class EventJobTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string PrivateNote = "private-order-note-4711";
    private const string PrivateTotal = "4711.824631";
    private const string Key = "erp-key-0123456789-0123456789-0123456789";

    private readonly ConcurrentQueue<Run> _runs = new();
    private readonly FakePortal _portal = new();
    private readonly FakePortal _otherPortal = new();
    private FakeDataverse _dataverse = null!;
    private IReadOnlyList<ProductSite> _sites = [];
    private Func<EventContext, Task> _handler = _ => Task.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        await _portal.StartAsync();
        await _otherPortal.StartAsync();
        _dataverse = await new FakeDataverse("main").StartAsync();
        _sites =
        [
            new ProductSite("customers", _dataverse, _dataverse.Site("customers", DataModel.Standard), _portal), new ProductSite("partners", _dataverse, _dataverse.Site("partners", DataModel.Standard), _otherPortal),
        ];
    }

    public async ValueTask DisposeAsync()
    {
        await _dataverse.DisposeAsync();
        await _portal.DisposeAsync();
        await _otherPortal.DisposeAsync();
    }

    [Fact]
    public async Task The_handler_knows_who_sent_the_event_and_for_which_sites()
    {
        await using var world = await StartAsync(sites: ["partners"]);

        var answer = await SendAsync(world, "e-1");

        await world.WaitForJobsAsync("succeeded", 1);
        var run = Assert.Single(_runs);
        Assert.Equal(new Originator(OriginatorKind.System, Name: "erp"), run.Originator);
        Assert.Equal(("e-1", 1, answer.Reference, "A-1"), (run.EventId, run.Attempt, run.Reference, run.Order.Number));
        // Only the sites of the caller, so a handler cannot tell pages of another site.
        Assert.Equal(("partners", "partners"), (run.Site, run.Sites));
    }

    [Fact]
    public async Task A_caller_without_sites_reaches_all_of_them()
    {
        await using var world = await StartAsync();

        await SendAsync(world, "e-1");

        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal(("customers", "customers partners"), (Assert.Single(_runs).Site, Assert.Single(_runs).Sites));
    }

    [Fact]
    public async Task A_deployment_cannot_redirect_a_saved_event_to_another_job_or_handler()
    {
        var handled = new ConcurrentQueue<string>();
        Task<RiftWorld> HostAsync(string? database) => RiftWorld.StartAsync(postgres, p =>
        {
            var erp = p.Caller("erp", CallerSignIn.ApiKey("X-Key"));
            p.Caller("other", CallerSignIn.ApiKey("X-Key")).Event<None>("unrelated").EventIdHeader("x-id").Handle((_, _, _) => Task.CompletedTask);
            foreach (var name in (string[])["before", "after"])
                p.Job<None, None>(name).WithoutRecord("test").Allow(Rule.Callers("erp", "other")).Handle((_, _, _) =>
                {
                    handled.Enqueue(name);
                    return Task.FromResult(None.Value);
                });
            void Register(string name, string? job)
            {
                var delivery = erp.Event<None>(name).EventIdHeader("x-id");
                if (job is not null) delivery.Starts(job);
                else delivery.Handle((_, _, _) =>
                {
                    handled.Enqueue(name);
                    return Task.CompletedTask;
                });
            }

            Register("changed", database is null ? "before" : "after");
            Register("added", database is null ? null : "after");
            Register("removed", database is null ? "before" : null);
            Register("kept", "before");
            Register("mismatch", "before");
        }, new()
        {
            ["Portaqor:Callers:erp:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}",
            ["Portaqor:Callers:other:KeyHashes"] = "sha256:" + new string('b', 64),
        },
            sites: _sites, database: database, runsJobs: database is not null);

        string database;
        await using (var receiver = await HostAsync(null))
        {
            database = receiver.Product.Database;
            foreach (var name in (string[])["changed", "added", "removed", "kept", "mismatch"])
                Assert.Equal(HttpStatusCode.Accepted, (await receiver.SendAsync("erp", name, "{}", ("X-Key", Key), ("x-id", name))).Status);
            await receiver.ExecuteAsync("UPDATE portaqor.job SET originator_name = 'other' WHERE job_type = 'hook:erp:mismatch'");
        }

        await using var worker = await HostAsync(database);
        await Eventually.PassesAsync(async () =>
            Assert.Equal(5L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type LIKE 'hook:%' AND finished_at IS NOT NULL")));
        Assert.Equal(4L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'denied'"));
        await worker.WaitForJobsAsync("succeeded", 2);
        Assert.Equal(["before"], handled);
        Assert.Equal(4L, await worker.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE job_type LIKE 'hook:%' AND job_version > 5"));
    }

    [Fact]
    public async Task A_handler_that_fails_runs_again_with_the_same_event_and_the_sender_never_hears_of_it()
    {
        _handler = context => context.Attempt < 3 ? throw new InvalidOperationException("Not yet.") : Task.CompletedTask;
        await using var world = await StartAsync();

        var answer = await SendAsync(world, "e-1");
        await Eventually.PassesAsync(async () =>
        {
            await world.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");
            Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'succeeded'"));
        }, TimeSpan.FromSeconds(20));

        Assert.Equal(HttpStatusCode.Accepted, answer.Status);
        Assert.Equal([1, 2, 3], _runs.Select(run => run.Attempt));
        Assert.Single(_runs.Select(run => (run.EventId, run.Reference, run.JobId)).Distinct());
        // The sender repeats it although it is done.
        Assert.Equal(answer.Reference, (await SendAsync(world, "e-1")).Reference);
        Assert.Equal((1, 1), await world.CountAsync());
    }

    [Fact]
    public async Task Only_the_chosen_fields_are_logged_and_only_while_somebody_asks_for_it()
    {
        await using var world = await StartAsync();
        await SendAsync(world, "e-1");
        await world.WaitForJobsAsync("succeeded", 1);
        var order = Assert.Single(_runs).Order;
        Assert.Equal(PrivateTotal, order.Total.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(PrivateNote, order.Note);
        Assert.DoesNotContain("starts with", world.Product.Logs.ToString(), StringComparison.Ordinal);

        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        world.Product.Services.GetRequiredService<ILogSwitches>().Add(work, new LogSwitch(Guid.CreateVersion7(), LogSwitchKind.Job, "hook:erp:order.changed", null, "staff:1", TimeSpan.FromMinutes(5)));
        await work.CommitAsync(RiftWorld.Token);
        await Eventually.PassesAsync(async () =>
        {
            await SendAsync(world, $"e-{Guid.NewGuid():N}");
            Assert.Contains(world.Product.Logs.Entries, line => line.Contains("hook:erp:order.changed starts with {\"number\":\"A-1\"}", StringComparison.Ordinal));
        }, TimeSpan.FromSeconds(20));

        // Check the raw values too, even if a log entry omits the JSON keys and quotes.
        var logs = world.Product.Logs.ToString();
        Assert.DoesNotContain(PrivateNote, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateTotal, logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_Portaqor_is_paused_events_are_accepted_and_wait()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var endpoint = new Dictionary<string, string?>
        {
            ["Portaqor:WebhookEndpoints:erp:Url"] = receiver.Url.AbsoluteUri, ["Portaqor:WebhookEndpoints:erp:AllowedNetworks:0"] = "127.0.0.0/8",
            ["Portaqor:WebhookEndpoints:erp:Types:0"] = "case.closed", ["Portaqor:WebhookEndpoints:erp:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
        };
        string database;
        await using (var paused = await StartAsync(new(endpoint) { ["Portaqor:Paused"] = "true" }))
        {
            database = paused.Product.Database;
            Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(paused, "e-1")).Status);
            var site = paused.Product.Services.GetRequiredService<Configuration.SiteRegistry>().Sites[0];
            await paused.Product.Services.GetRequiredService<CallFactory>().Create(new CallStart
            {
                Kind = CallKind.Operation, Name = "operation test", Site = site, Originator = new Originator(OriginatorKind.System, Name: "test"), Reference = "TEST-TEST", Services = paused.Product.Services,
            }).Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token);

            // Twenty times as long as the engine needs to find work.
            await Task.Delay(TimeSpan.FromSeconds(2), RiftWorld.Token);
            Assert.Equal(2, await paused.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued'"));
            Assert.Empty(_runs);
            Assert.Empty(receiver.Requests);
        }

        await using var world = await StartAsync(endpoint, database);

        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal("e-1", Assert.Single(_runs).EventId);
        Assert.Single(receiver.Requests);
    }

    [Fact]
    public async Task A_queued_event_cannot_run_on_a_site_removed_from_the_caller()
    {
        string database;
        await using (var paused = await StartAsync(new() { ["Portaqor:Paused"] = "true" }, sites: ["partners"]))
        {
            database = paused.Product.Database;
            Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(paused, "e-1")).Status);
            Assert.Equal("queued", await paused.ScalarAsync<string>("SELECT state FROM portaqor.job"));
        }

        await using var world = await StartAsync(database: database, sites: ["customers"]);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(world, "e-2")).Status);
        await Eventually.PassesAsync(async () =>
            Assert.Equal(2L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NOT NULL")));

        Assert.Equal("denied", await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE site = 'partners'"));
        Assert.Equal("succeeded", await world.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE site = 'customers'"));
        var run = Assert.Single(_runs);
        Assert.Equal(("e-2", "customers", "customers"), (run.EventId, run.Site, run.Sites));
    }

    private static Task<Answer> SendAsync(RiftWorld world, string id) => world.SendAsync("erp", "order.changed", $$"""{"number":"A-1","eventId":"{{id}}","total":{{PrivateTotal}},"note":"{{PrivateNote}}"}""", ("X-Key", Key));

    private Task<RiftWorld> StartAsync(Dictionary<string, string?>? settings = null, string? database = null, string[]? sites = null)
    {
        var all = new Dictionary<string, string?> { ["Portaqor:Callers:erp:KeyHashes"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))}" };
        foreach (var (key, value) in settings ?? []) all[key] = value;
        return RiftWorld.StartAsync(postgres, p =>
        {
            var erp = p.Caller("erp", CallerSignIn.ApiKey("X-Key"));
            if (sites is not null) erp.OnSites(sites);
            erp.Event<Delivery>("order.changed").EventId(order => order.EventId).Logs(order => new { order.Number }).Handle(async (context, order, _) =>
            {
                _runs.Enqueue(new Run(context.Originator, context.EventId, context.Attempt, context.Reference, order, context.Site.Name, string.Join(' ', context.Sites.Select(site => site.Name)), context.JobId));
                await _handler(context);
            });
            p.Webhook<CaseClosed>("case.closed");
        }, all, sites: _sites, database: database, runsJobs: true);
    }

    private sealed record Delivery(string Number, string EventId, decimal Total, string Note);
    private sealed record Run(Originator Originator, string EventId, int Attempt, string Reference, Delivery Order, string Site, string Sites, Guid JobId);
}
