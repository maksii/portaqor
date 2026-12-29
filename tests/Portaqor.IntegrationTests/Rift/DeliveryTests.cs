using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Rift;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

public sealed record CaseClosed(Guid CaseId, string Text);

public sealed record NobodyWaits(string Text);

/// <summary>Outgoing webhooks: stored with the work, signed, repeated, paused and sent again.</summary>
public sealed class DeliveryTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Endpoint = "Portaqor:WebhookEndpoints:erp:";
    private static readonly string First = Secret(1);
    private static readonly string Second = Secret(2);

    private FakeReceiver _receiver = null!;

    public async ValueTask InitializeAsync() => _receiver = await FakeReceiver.StartAsync();

    public ValueTask DisposeAsync() => _receiver.DisposeAsync();

    [Fact]
    [Trait("Standard", "Standard Webhooks")]
    public async Task A_webhook_arrives_signed_with_every_secret()
    {
        await using var world = await StartAsync(new() { [Endpoint + "Secrets:1"] = Second });
        var payload = new CaseClosed(Guid.NewGuid(), "Grüße <b>\u2028");
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await SendAsync(world, payload);

        var request = (await _receiver.WaitForAsync(1)).Single();
        var (id, timestamp) = (request.Headers["webhook-id"], request.Headers["webhook-timestamp"]);
        Assert.Equal(("POST", "/hook", "application/json"), (request.Method, request.Address, request.Headers["Content-Type"]));
        Assert.True(Guid.TryParseExact(id, "D", out _));
        Assert.InRange(long.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture), before, before + 30);
        Assert.Equal($"{Sign(First, request)} {Sign(Second, request)}", request.Headers["webhook-signature"]);
        var body = JsonSerializer.Deserialize<JsonElement>(request.Body);
        Assert.Equal(["type", "timestamp", "data"], body.EnumerateObject().Select(member => member.Name));
        Assert.Equal("case.closed", body.GetProperty("type").GetString());
        Assert.InRange(body.GetProperty("timestamp").GetDateTimeOffset().ToUnixTimeSeconds(), before, before + 30);
        Assert.Equal((payload.CaseId, payload.Text), (body.GetProperty("data").GetProperty("caseId").GetGuid(), body.GetProperty("data").GetProperty("text").GetString()));
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal("1 204", await world.ScalarAsync<string>("SELECT concat_ws(' ', tries, last_status, last_error) FROM portaqor.webhook_delivery"));
        // A healthy endpoint has no row, so its deliveries do not wait for each other.
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_endpoint"));
    }

    /// <summary>Only the start checks the settings. A second secret with a typing error, added later, must not stop what the first one signs.</summary>
    [Fact]
    public async Task A_bad_secret_added_while_the_service_runs_signs_nothing_and_stops_nothing()
    {
        await using var world = await StartAsync();
        var configuration = (IConfigurationRoot)world.Product.Services.GetRequiredService<IConfiguration>();
        configuration[Endpoint + "Secrets:1"] = "whsec_new-secret!";
        configuration[Endpoint + "Secrets:2"] = "abc";
        configuration.Reload();

        await SendAsync(world);

        var request = (await _receiver.WaitForAsync(1)).Single();
        Assert.Equal(Sign(First, request), request.Headers["webhook-signature"]);
        Assert.Contains(world.Product.Logs.Entries, line => line.Contains("A value of " + Endpoint + "Secrets is not", StringComparison.Ordinal));
        Assert.DoesNotContain("new-secret", world.Product.Logs.ToString(), StringComparison.Ordinal);
        await world.WaitForJobsAsync("succeeded", 1);

        // Without any good secret nothing is sent, and the delivery and the endpoint say so.
        configuration[Endpoint + "Secrets:0"] = "whsec_typo!";
        configuration.Reload();
        await SendAsync(world);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<int>("SELECT failures FROM portaqor.webhook_endpoint")), TimeSpan.FromSeconds(20));
        Assert.Contains("nothing was sent", await world.ScalarAsync<string>("SELECT last_error FROM portaqor.webhook_delivery WHERE last_error IS NOT NULL"), StringComparison.Ordinal);
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task A_failed_delivery_is_repeated_with_the_same_id()
    {
        _receiver.Script.Next(Reply.Status(500, "MARKED-ANSWER"), Reply.Status(500, "MARKED-ANSWER"));
        await using var world = await StartAsync();

        await SendAsync(world);
        await HurryUntilAsync(world, () => _receiver.Requests.Count == 3);

        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal([500, 500, 204], _receiver.Requests.Select(request => request.Status));
        Assert.Single(_receiver.Requests.Select(request => request.Headers["webhook-id"]).Distinct());
        Assert.Single(_receiver.Requests.Select(request => request.Text).Distinct());
        Assert.All(_receiver.Requests, request => Assert.Equal(Sign(First, request), request.Headers["webhook-signature"]));
        Assert.Equal("3 204", await world.ScalarAsync<string>("SELECT concat_ws(' ', tries, last_status, last_error) FROM portaqor.webhook_delivery"));
        Assert.DoesNotContain("MARKED-ANSWER", await world.DumpAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await world.ScalarAsync<int>("SELECT failures FROM portaqor.webhook_endpoint"));
    }

    [Fact]
    public async Task The_receiver_can_set_a_retry_delay_attempt_budget_and_pause_conditions()
    {
        _receiver.Script.Always(Reply.Status(500));
        await using var world = await StartAsync(new()
        {
            [Endpoint + "Attempts"] = "2",
            [Endpoint + "RetryDelay"] = "00:02:00",
            [Endpoint + "PauseAfterFailures"] = "2",
            [Endpoint + "PauseAfter"] = "00:00:00",
        });
        await SendAsync(world);
        await WaitForTriesAsync(world, 1);
        Assert.False(await IsPausedAsync(world));
        var delay = await world.ScalarAsync<TimeSpan>("SELECT run_after - last_try_at FROM portaqor.job j JOIN portaqor.webhook_delivery d ON d.job_id = j.id WHERE state = 'queued'");
        Assert.InRange(delay, TimeSpan.FromSeconds(119), TimeSpan.FromSeconds(121));
        await HurryAsync(world);
        await world.WaitForJobsAsync("failed", 1);
        Assert.True(await IsPausedAsync(world));
        Assert.Equal(2, _receiver.Requests.Count);
    }

    [Fact]
    public async Task A_receiver_can_refuse_a_message_after_a_shorter_wait()
    {
        _receiver.Script.Next(Reply.Status(500));
        await using var world = await StartAsync(new() { [Endpoint + "MaxAge"] = "00:02:00", [Endpoint + "RetryDelay"] = "00:01:00" });
        await SendAsync(world);
        await WaitForTriesAsync(world, 1);
        await world.ExecuteAsync("UPDATE portaqor.job SET created_at = now() - interval '3 minutes'");
        await HurryAsync(world);
        await world.WaitForJobsAsync("failed", 1);
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task There_are_ten_attempts_and_the_last_one_comes_before_three_days()
    {
        _receiver.Script.Always(Reply.Status(500));
        await using var world = await StartAsync();
        await SendAsync(world);

        var total = TimeSpan.Zero;
        List<TimeSpan> waits = [];
        for (var attempt = 1; attempt < 10; attempt++)
        {
            await WaitForTriesAsync(world, attempt);
            var wait = await world.ScalarAsync<TimeSpan>("SELECT run_after - last_try_at FROM portaqor.job j JOIN portaqor.webhook_delivery d ON d.job_id = j.id WHERE state = 'queued'");
            waits.Add(TimeSpan.FromSeconds(Math.Round(wait.TotalSeconds)));
            total += wait;
            await HurryAsync(world);
        }

        await world.WaitForJobsAsync("failed", 1);
        Assert.Equal(10, _receiver.Requests.Count);
        Assert.Equal(["00:00:05", "00:05:00", "00:30:00", "02:00:00", "05:00:00", "10:00:00", "14:00:00", "20:00:00", "20:00:00"], waits.Select(wait => wait.ToString()));
        Assert.InRange(total, TimeSpan.FromHours(71), TimeSpan.FromHours(72));
        Assert.Contains("answered 500", await world.ScalarAsync<string>("SELECT last_error FROM portaqor.webhook_delivery"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_endpoint_that_fails_for_an_hour_is_paused_until_staff_resume_it()
    {
        _receiver.Script.Always(Reply.Status(500));
        await using var world = await StartAsync();
        // Nineteen failures in a few minutes are no reason yet.
        await world.ExecuteAsync("INSERT INTO portaqor.webhook_endpoint (environment, site, name, failures, failing_since) VALUES ('main', 'customers', 'erp', 25, now() - interval '59 minutes')");
        await SendAsync(world);
        await WaitForTriesAsync(world, 1);
        Assert.False(await IsPausedAsync(world));

        await world.ExecuteAsync("UPDATE portaqor.webhook_endpoint SET failures = 18, failing_since = now() - interval '61 minutes'");
        await HurryAsync(world);
        await WaitForTriesAsync(world, 2);
        Assert.False(await IsPausedAsync(world));
        await HurryAsync(world);
        await WaitForTriesAsync(world, 3);
        Assert.True(await IsPausedAsync(world));
        Assert.Contains(world.Product.Logs.Entries, line => line.Contains("is paused", StringComparison.Ordinal));

        // Nothing is sent, nothing is counted, and new deliveries wait too.
        _receiver.Script.Clear();
        await HurryAsync(world);
        await SendAsync(world);
        await Eventually.PassesAsync(async () => Assert.Equal(2, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued' AND deferrals = 1")), TimeSpan.FromSeconds(10));
        Assert.Equal(3, _receiver.Requests.Count);
        Assert.Equal(3, await world.ScalarAsync<int>("SELECT max(failures) FROM portaqor.job"));

        await ControlAsync(world, (control, work) => control.Resume(work, Site(world), "erp", "staff:1"));

        await _receiver.WaitForAsync(5);
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal("0 staff:1", await world.ScalarAsync<string>("SELECT concat_ws(' ', failures, changed_by, paused_at) FROM portaqor.webhook_endpoint"));
        await IsConflictAsync(() => ControlAsync(world, (control, work) => control.Resume(work, Site(world), "erp", "staff:1")));
        await IsConflictAsync(() => ControlAsync(world, (control, work) => control.Resume(work, Site(world), "unknown", "staff:1")));
    }

    [Fact]
    public async Task Staff_send_a_failed_delivery_again()
    {
        _receiver.Script.Always(Reply.Status(500));
        await using var world = await StartAsync();
        await SendAsync(world);
        await WaitForTriesAsync(world, 1);
        var delivery = await world.ScalarAsync<Guid>("SELECT id FROM portaqor.webhook_delivery");

        // It still has attempts left, and a second job would send it twice.
        await IsConflictAsync(() => AgainAsync(world, delivery));
        await world.ExecuteAsync("UPDATE portaqor.job SET state = 'failed', finished_at = now()");
        _receiver.Script.Clear();

        // Two people click at the same moment.
        var clicks = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try
            {
                await AgainAsync(world, delivery);
                return true;
            }
            catch (PortaqorException exception) when (exception.Code == ErrorCode.Conflict)
            {
                return false;
            }
        }));

        Assert.Single(clicks, done => done);
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal(2, _receiver.Requests.Count);
        Assert.Single(_receiver.Requests.Select(request => request.Headers["webhook-id"]).Distinct());
        Assert.Equal("2 succeeded", await world.ScalarAsync<string>("SELECT concat_ws(' ', tries, state) FROM portaqor.webhook_delivery d JOIN portaqor.job j ON j.id = d.job_id"));
        // Also one that arrived, for a receiver that lost it.
        await AgainAsync(world, delivery);
        await _receiver.WaitForAsync(3);
        await IsConflictAsync(() => AgainAsync(world, Guid.NewGuid()));
    }

    [Fact]
    public async Task Preparing_a_large_delivery_avoids_a_second_copy_of_the_envelope()
    {
        await using var world = await StartAsync(runsJobs: false);
        var call = Call(world);
        var units = world.Product.Services.GetRequiredService<WorkUnits>();
        var payload = new CaseClosed(Guid.NewGuid(), new string('x', 768 * 1024));
        var oversized = new CaseClosed(Guid.NewGuid(), new string('x', 1024 * 1024));
        // The serializer rents buffers. Use the smallest warmed measurement in case another test took one.
        await MeasureAsync();
        var (written, refused) = await MeasureAsync();
        for (var pass = 0; pass < 2; pass++)
        {
            var next = await MeasureAsync();
            written = Math.Min(written, next.Item1);
            refused = Math.Min(refused, next.Item2);
        }
        Assert.True(written < 3500 * 1024, $"{written} bytes to prepare a delivery");
        Assert.True(refused < 1600 * 1024, $"{refused} bytes to reject an oversized delivery");
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery"));

        Task<(long, long)> MeasureAsync() => call.InUnitOfWorkAsync(units.Begin(), async () =>
        {
            // Measure only synchronous preparation, excluding the database and any work after an await.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var prepared = call.Webhooks.SendAsync(payload, RiftWorld.Token);
            var written = GC.GetAllocatedBytesForCurrentThread() - before;
            await prepared;
            before = GC.GetAllocatedBytesForCurrentThread();
            await Assert.ThrowsAsync<InvalidOperationException>(() => call.Webhooks.SendAsync(oversized, RiftWorld.Token));
            var refused = GC.GetAllocatedBytesForCurrentThread() - before;
            return (written, refused);
        });
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_work_around_it_is_not_stored()
    {
        await using var world = await StartAsync();
        var call = Call(world);
        var units = world.Product.Services.GetRequiredService<WorkUnits>();

        var forgotten = units.Begin();
        await call.InUnitOfWorkAsync(forgotten, () => SendAsync(call));
        var stored = units.Begin();
        await call.InUnitOfWorkAsync(stored, () => SendAsync(call));
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery"));

        await stored.CommitAsync(RiftWorld.Token);

        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Single(_receiver.Requests);
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery"));

        static async Task<int> SendAsync(CallState call)
        {
            await call.Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token);
            return 0;
        }
    }

    [Fact]
    public async Task An_operation_that_may_only_read_sends_no_webhook()
    {
        await using var world = await StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(world, readOnly: true).Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token));

        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery"));
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task Each_receiver_gets_what_it_is_registered_for()
    {
        await using var world = await StartAsync(new()
        {
            ["Portaqor:WebhookEndpoints:all:Url"] = new Uri(_receiver.Url, "/all").AbsoluteUri,
            ["Portaqor:WebhookEndpoints:all:AllowedNetworks:0"] = "127.0.0.0/8",
            ["Portaqor:WebhookEndpoints:all:Types:0"] = "case.closed",
            ["Portaqor:WebhookEndpoints:all:Types:1"] = "nobody.waits",
            ["Portaqor:WebhookEndpoints:all:Secrets"] = Second,
        });
        var contact = Guid.NewGuid();

        await Call(world, new Originator(OriginatorKind.Contact, contact)).Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token);
        await Call(world).Webhooks.SendAsync(new NobodyWaits("x"), RiftWorld.Token);

        await world.WaitForJobsAsync("succeeded", 3);
        Assert.Equal(["/all", "/all", "/hook"], _receiver.Requests.Select(request => request.Address).Order());
        // The two messages of one event have different IDs, because each is a delivery of its own.
        Assert.Equal(3, _receiver.Requests.Select(request => request.Headers["webhook-id"]).Distinct().Count());
        // The contact is known for erasure, and does not count as the one whose jobs these are.
        Assert.Equal(2, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery WHERE contact_id = $1", contact));
        Assert.Equal("system webhook", await world.ScalarAsync<string>("SELECT DISTINCT concat_ws(' ', originator_kind, contact_id, originator_name) FROM portaqor.job"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(world).Webhooks.SendAsync("not registered", RiftWorld.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call(world).Webhooks.SendAsync(new NobodyWaits(new string('x', 1024 * 1024)), RiftWorld.Token));
    }

    [Fact]
    public async Task A_receiver_gets_only_what_concerns_its_sites()
    {
        await using var dataverse = await new FakeDataverse("main").StartAsync();
        await using var customers = await new FakePortal().StartAsync();
        await using var partners = await new FakePortal().StartAsync();
        await using var world = await StartAsync(
            new() { [Endpoint + "Sites:0"] = "partners" },
            [new ProductSite("customers", dataverse, dataverse.Site("customers", DataModel.Standard), customers), new ProductSite("partners", dataverse, dataverse.Site("partners", DataModel.Standard), partners)]);

        await SendFromAsync("customers");
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_delivery"));
        await SendFromAsync("partners");
        // Work for several sites sends once, and the delivery belongs to the site that the receiver is for.
        await SendFromAsync("customers", "partners");

        await _receiver.WaitForAsync(2);
        await world.WaitForJobsAsync("succeeded", 2);
        Assert.Equal(["partners", "partners"], await world.ScalarAsync<string[]>("SELECT array_agg(site) FROM portaqor.webhook_delivery"));

        Task SendFromAsync(params string[] names)
        {
            var sites = names.Select(name => world.Product.Services.GetRequiredService<SiteRegistry>().Find(name)!).ToList();
            var call = world.Product.Services.GetRequiredService<CallFactory>().Create(new CallStart
            {
                Kind = CallKind.Operation, Name = "operation test", Site = sites[0], Sites = sites, Originator = new Originator(OriginatorKind.System, Name: "test"), Reference = "TEST-TEST",
                Services = world.Product.Services,
            });
            return call.Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token);
        }
    }

    [Theory]
    [InlineData("Sites:0", "partners")]
    [InlineData("Types:0", "nobody.waits")]
    public async Task A_queued_message_and_a_staff_resend_must_still_match_the_receiver(string setting, string value)
    {
        await using var dataverse = await new FakeDataverse("main").StartAsync();
        await using var customers = await new FakePortal().StartAsync();
        await using var partners = await new FakePortal().StartAsync();
        ProductSite[] sites =
        [
            new("customers", dataverse, dataverse.Site("customers", DataModel.Standard), customers),
            new("partners", dataverse, dataverse.Site("partners", DataModel.Standard), partners),
        ];
        await using var original = await StartAsync(sites: sites, runsJobs: false);
        await SendAsync(original);
        var delivery = await original.ScalarAsync<Guid>("SELECT id FROM portaqor.webhook_delivery WHERE site = 'customers' AND event_type = 'case.closed'");

        // The same receiver name now covers fewer sites or different messages.
        await using var current = await StartAsync(new() { [Endpoint + setting] = value }, sites, database: original.Product.Database);
        await Eventually.PassesAsync(async () => Assert.Equal(1L, await current.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NOT NULL")));
        Assert.Empty(_receiver.Requests);
        Assert.Equal("failed", await current.ScalarAsync<string>("SELECT state FROM portaqor.job"));
        await IsConflictAsync(() => AgainAsync(current, delivery));
        Assert.Equal(1, await current.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Equal(0, await current.ScalarAsync<int>("SELECT tries FROM portaqor.webhook_delivery"));
    }

    [Fact]
    public async Task A_site_name_in_a_different_environment_cannot_receive_an_old_delivery()
    {
        await using var world = await StartAsync(runsJobs: false);
        await SendAsync(world);
        var delivery = await world.ScalarAsync<Guid>("SELECT id FROM portaqor.webhook_delivery");
        await world.ExecuteAsync("UPDATE portaqor.webhook_delivery SET environment = 'previous'");
        await world.ExecuteAsync("UPDATE portaqor.job SET environment = 'previous', state = 'failed', finished_at = now()");

        await IsConflictAsync(() => AgainAsync(world, delivery));

        Assert.Equal(1L, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Empty(_receiver.Requests);
    }

    [Fact]
    public async Task An_erased_or_very_old_delivery_is_not_sent()
    {
        _receiver.Script.Always(Reply.Status(500));
        await using var world = await StartAsync();
        await SendAsync(world);
        await WaitForTriesAsync(world, 1);

        await world.ExecuteAsync("UPDATE portaqor.job SET created_at = now() - interval '73 hours'");
        await HurryAsync(world);

        await world.WaitForJobsAsync("failed", 1);
        Assert.Single(_receiver.Requests);
        Assert.Contains("older than three days", await world.ScalarAsync<string>("SELECT string_agg(detail::text, ' ') FROM portaqor.job_timeline"), StringComparison.Ordinal);

        await SendAsync(world);
        await Eventually.TrueAsync(() => _receiver.Requests.Count == 2);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE state = 'queued'")));
        await world.ExecuteAsync("DELETE FROM portaqor.webhook_delivery");
        await HurryAsync(world);

        await world.WaitForJobsAsync("failed", 2);
        Assert.Equal(2, _receiver.Requests.Count);
    }

    [Fact]
    public async Task Redirects_slow_answers_and_lost_connections_are_failures()
    {
        await using var other = await FakeReceiver.StartAsync();
        _receiver.Script.Next(Reply.Redirect(other.Url.AbsoluteUri, 307), Reply.After(TimeSpan.FromMinutes(1)), Reply.Drop(), Reply.Status(410), Reply.SlowBody(100_000, 1000, TimeSpan.FromMilliseconds(5)));
        await using var world = await StartAsync(new() { [Endpoint + "Timeout"] = "00:00:01" });
        await SendAsync(world);

        List<string> errors = [];
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await WaitForTriesAsync(world, attempt);
            errors.Add(await world.ScalarAsync<string>("SELECT concat_ws(' ', last_status, last_error) FROM portaqor.webhook_delivery"));
            await HurryAsync(world);
        }

        // The status is the answer. A body without an end holds nobody.
        await world.WaitForJobsAsync("succeeded", 1);
        Assert.Equal("307 The receiver answered 307.", errors[0]);
        Assert.Contains("within 1 seconds", errors[1], StringComparison.Ordinal);
        Assert.Contains("cannot be reached", errors[2], StringComparison.Ordinal);
        Assert.Equal("410 The receiver answered 410.", errors[3]);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task A_receiver_with_a_private_address_is_refused()
    {
        await using var world = await StartAsync(new() { [Endpoint + "Url"] = "https://127.0.0.1:1/hook", [Endpoint + "AllowedNetworks:0"] = null });

        await SendAsync(world);

        await WaitForTriesAsync(world, 1);
        Assert.Contains("private or special and not in AllowedNetworks", await world.ScalarAsync<string>("SELECT last_error FROM portaqor.webhook_delivery"), StringComparison.Ordinal);
    }

    private static string Secret(byte seed) => "whsec_" + Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());

    /// <summary>Computed here and not by the product.</summary>
    private static string Sign(string secret, ReceivedRequest request) => "v1," + Convert.ToBase64String(HMACSHA256.HashData(
        Convert.FromBase64String(secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{request.Headers["webhook-id"]}.{request.Headers["webhook-timestamp"]}.").Concat(request.Body).ToArray()));

    private static SiteRuntime Site(RiftWorld world) => world.Product.Services.GetRequiredService<SiteRegistry>().Sites[0];

    private static CallState Call(RiftWorld world, Originator? originator = null, bool readOnly = false) => world.Product.Services.GetRequiredService<CallFactory>().Create(new CallStart
    {
        Kind = CallKind.Operation, Name = "operation test", Site = Site(world), Originator = originator ?? new Originator(OriginatorKind.System, Name: "test"), Reference = "TEST-TEST",
        Services = world.Product.Services, ReadOnly = readOnly,
    });

    private static Task SendAsync(RiftWorld world, CaseClosed? payload = null) => Call(world).Webhooks.SendAsync(payload ?? new CaseClosed(Guid.NewGuid(), "x"), RiftWorld.Token);

    private static async Task ControlAsync(RiftWorld world, Action<IDeliveryControl, UnitOfWork> act)
    {
        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        act(world.Product.Services.GetRequiredService<IDeliveryControl>(), work);
        await work.CommitAsync(RiftWorld.Token);
    }

    private static async Task AgainAsync(RiftWorld world, Guid delivery)
    {
        var work = world.Product.Services.GetRequiredService<WorkUnits>().Begin();
        await world.Product.Services.GetRequiredService<IDeliveryControl>().SendAgainAsync(work, delivery, RiftWorld.Token);
        await work.CommitAsync(RiftWorld.Token);
    }

    private static async Task IsConflictAsync(Func<Task> act) => Assert.Equal(ErrorCode.Conflict, (await Assert.ThrowsAsync<PortaqorException>(act)).Code);

    private static Task<bool> IsPausedAsync(RiftWorld world) => world.ScalarAsync<bool>("SELECT paused_at IS NOT NULL FROM portaqor.webhook_endpoint");

    private static Task WaitForTriesAsync(RiftWorld world, int count) => Eventually.PassesAsync(async () => Assert.Equal(count, await world.ScalarAsync<int>("SELECT max(tries) FROM portaqor.webhook_delivery")), TimeSpan.FromSeconds(20));

    /// <summary>The time that the next attempts wait for has come.</summary>
    private static Task HurryAsync(RiftWorld world) => world.ExecuteAsync("UPDATE portaqor.job SET run_after = now() - interval '5 seconds' WHERE state = 'queued'");

    private static Task HurryUntilAsync(RiftWorld world, Func<bool> done) => Eventually.TrueAsync(async () =>
    {
        await HurryAsync(world);
        return done();
    }, TimeSpan.FromSeconds(20), "all attempts");

    private Task<RiftWorld> StartAsync(Dictionary<string, string?>? settings = null, IReadOnlyList<ProductSite>? sites = null, bool runsJobs = true, string? database = null)
    {
        var all = new Dictionary<string, string?>
        {
            [Endpoint + "Url"] = new Uri(_receiver.Url, "/hook").AbsoluteUri, [Endpoint + "AllowedNetworks:0"] = "127.0.0.0/8", [Endpoint + "Types:0"] = "case.closed", [Endpoint + "Secrets:0"] = First,
        };
        foreach (var (key, value) in settings ?? []) all[key] = value;
        return RiftWorld.StartAsync(postgres, p => p.Webhook<CaseClosed>("case.closed").Webhook<NobodyWaits>("nobody.waits"), all, runsJobs: runsJobs, sites: sites, database: database);
    }
}
