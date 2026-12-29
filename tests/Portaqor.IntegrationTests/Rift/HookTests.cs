using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>What an event of a test holds.</summary>
public sealed record OrderChanged(string Number, string? EventId = null, int Lines = 0);

/// <summary>The contract of <c>POST /v1/hooks/{caller}/{event}</c>, with keys, which need no signature.</summary>
public sealed class HookTests(PostgresFixture postgres)
{
    private const string Key = "erp-key-0123456789-0123456789-0123456789";
    private const string OtherKey = "shop-key-0123456789-0123456789-012345678";
    private const string Body = """{"number":"A-1","eventId":"e-1"}""";

    [Fact]
    public async Task An_event_is_stored_as_a_job_with_its_declared_fields_only()
    {
        await using var world = await StartAsync();

        var answer = await world.SendAsync("erp", "order.changed", """{"number":"A-1","eventId":"e-1","lines":3,"secret":"MARKED-FIELD","nested":{"x":"MARKED-FIELD"}}""", ("X-Key", Key));

        Assert.Equal(HttpStatusCode.Accepted, answer.Status);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}$", answer.Reference);
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Equal(answer.Reference, await world.ScalarAsync<string>("SELECT reference FROM portaqor.incoming_event WHERE event_id = 'e-1'"));
        Assert.Equal(
            "hook:erp:order.changed queued system erp customers 5 e-1 A-1 3",
            await world.ScalarAsync<string>(
                "SELECT concat_ws(' ', job_type, state, originator_kind, originator_name, site, max_failures, context ->> 'eventId', input ->> 'number', input ->> 'lines') FROM portaqor.job"));
        var everything = await world.DumpAsync();
        Assert.Contains("A-1", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("MARKED-FIELD", everything, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, everything + world.Product.Logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeated_event_gets_the_same_answer_and_does_nothing()
    {
        await using var world = await StartAsync();
        var second = await world.AddInstanceAsync();

        var first = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));
        var again = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));

        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (first.Status, again.Status));
        Assert.Equal(first.Reference, again.Reference);
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.Equal(1, await world.ScalarAsync<int>("SELECT duplicates FROM portaqor.incoming_event"));

        // At the same moment, on two instances
        var together = await Task.WhenAll(Enumerable.Range(0, 20).Select(number => world.SendAsync(
            "/v1/hooks/erp/order.changed", new StringContent("""{"number":"A-2","eventId":"e-2"}"""), [("X-Key", Key)], number % 2 == 0 ? world.Product : second)));

        Assert.All(together, answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
        Assert.Single(together.Select(answer => answer.Reference).Distinct());
        Assert.Equal((2, 2), await world.CountAsync());
        Assert.Equal(19, await world.ScalarAsync<int>("SELECT duplicates FROM portaqor.incoming_event WHERE event_id = 'e-2'"));
    }

    [Fact]
    public async Task The_same_id_from_another_caller_or_for_another_event_is_another_event()
    {
        await using var world = await StartAsync();

        await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));
        await world.SendAsync("erp", "order.closed", Body, ("X-Key", Key), ("X-Event", "e-1"));
        await world.SendAsync("shop", "order.changed", Body, ("X-Key", OtherKey));

        Assert.Equal((3, 3), await world.CountAsync());
    }

    [Theory]
    // No key, a wrong one, the start of the right one
    [InlineData("erp", "order.changed")]
    [InlineData("erp", "order.changed", "wrong-key-0123456789-0123456789-0123456789")]
    [InlineData("erp", "order.changed", "erp-key-0123456789-0123456789-012345678")]
    // The key of another caller, and a right key for an event of the other one
    [InlineData("erp", "order.changed", OtherKey)]
    [InlineData("shop", "order.changed", Key)]
    [InlineData("erp", "shop.only", Key)]
    [InlineData("nobody", "order.changed", Key)]
    public async Task A_wrong_credential_is_refused_and_leaves_nothing(string caller, string @event, params string[] keys)
    {
        await using var world = await StartAsync();

        var answer = await world.SendAsync(caller, @event, Body, [.. keys.Select(key => ("X-Key", key))]);

        Assert.Equal((HttpStatusCode.Unauthorized, "sign_in"), (answer.Status, answer.Code));
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.Equal(RefusalReason.Caller, Assert.Single(world.Journal.Refusals).Reason);
        // Nothing in the answer tells which part was wrong.
        Assert.Equal(["type", "title", "status", "code", "reference"], answer.Body.EnumerateObject().Select(member => member.Name));
        Assert.DoesNotContain("erp-key", world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(31, HttpStatusCode.Unauthorized)]
    [InlineData(32, HttpStatusCode.Accepted)]
    public async Task A_configured_key_that_is_too_short_does_not_work_and_the_log_says_so(int length, HttpStatusCode expected)
    {
        var key = new string('k', length);
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:KeyHashes:0"] = Hash(key) });

        var answer = await world.SendAsync("erp", "order.changed", Body, ("X-Key", key));

        Assert.Equal(expected, answer.Status);
        Assert.Equal(expected is HttpStatusCode.Accepted ? 0 : 1, world.Journal.Refusals.Count(refusal => refusal.Detail!.Contains("fewer than 32", StringComparison.Ordinal)));
        Assert.DoesNotContain(key, world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_or_an_event_id_that_appears_twice_is_refused()
    {
        await using var world = await StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await world.SendLinesAsync("/v1/hooks/erp/order.closed", Body, ("X-Key", Key), ("X-Key", Key), ("X-Event", "e-1")));
        Assert.Equal(HttpStatusCode.BadRequest, await world.SendLinesAsync("/v1/hooks/erp/order.closed", Body, ("X-Key", Key), ("X-Event", "e-1"), ("X-Event", "e-2")));
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.Equal(HttpStatusCode.Accepted, await world.SendLinesAsync("/v1/hooks/erp/order.closed", Body, ("X-Key", Key), ("X-Event", "e-1")));
    }

    [Fact]
    public async Task Two_keys_work_until_one_is_removed_without_a_restart()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:KeyHashes:1"] = Hash("new-key-0123456789-0123456789-0123456789") });

        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", "new-key-0123456789-0123456789-0123456789"))).Status);

        var configuration = (Microsoft.Extensions.Configuration.IConfigurationRoot)world.Product.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        configuration["Portaqor:Callers:erp:KeyHashes:0"] = "";
        configuration.Reload();

        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", "new-key-0123456789-0123456789-0123456789"))).Status);
    }

    [Theory]
    [InlineData("order.changed", """{"number":"A-1"}""", null)]
    [InlineData("order.changed", """{"number":"A-1","eventId":""}""", null)]
    [InlineData("order.changed", """{"number":"A-1","eventId":"a\nb"}""", null)]
    [InlineData("order.closed", """{"number":"A-1"}""", null)]
    [InlineData("order.closed", """{"number":"A-1"}""", "")]
    public async Task A_call_without_an_event_id_is_refused(string @event, string body, string? id)
    {
        await using var world = await StartAsync();

        var answer = await world.SendAsync("erp", @event, body, [("X-Key", Key), .. id is null ? Array.Empty<(string, string)>() : [("X-Event", id)]]);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid"), (answer.Status, answer.Code));
        Assert.Equal((0, 0), await world.CountAsync());
        var tooLong = await world.SendAsync("erp", "order.closed", body, ("X-Key", Key), ("X-Event", new string('x', 201)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.closed", body, ("X-Key", Key), ("X-Event", new string('x', 200)))).Status);
    }

    [Theory]
    [InlineData("no json")]
    [InlineData("null")]
    [InlineData("""{"number":5,"eventId":"e-1"}""")]
    [InlineData("""{"eventId":"e-1"}""")]
    [InlineData("""{"number":"A-1","number":"A-2","eventId":"e-1"}""")]
    public async Task A_body_of_another_form_is_refused(string body)
    {
        await using var world = await StartAsync();

        var answer = await world.SendAsync("erp", "order.changed", body, ("X-Key", Key));

        Assert.Equal((HttpStatusCode.BadRequest, "invalid"), (answer.Status, answer.Code));
        Assert.NotEmpty(answer.Body.GetProperty("errors").EnumerateObject());
        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Fact]
    public async Task A_caller_can_choose_its_deadline_and_suppress_receipt_logs()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:ReceiveTimeout"] = "00:00:05", ["Portaqor:Callers:erp:LogReceipts"] = "false" });
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("shop", "order.changed", Body, ("X-Key", OtherKey))).Status);
        Assert.Contains(world.Product.Logs.Entries, line => line.Contains("shop sent order.changed", StringComparison.Ordinal));
        Assert.DoesNotContain(world.Product.Logs.Entries, line => line.Contains("erp sent order.changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_event_can_restrict_input_and_failure_information()
    {
        await using var world = await RiftWorld.StartAsync(postgres, p =>
        {
            var erp = p.Caller("erp", CallerSignIn.ApiKey("X-Key"));
            erp.Event<OrderChanged>("private").EventId(order => order.EventId).MaxBodyKb(1)
                .FailureDisclosure(FailureDisclosure.CodeOnly).Handle((_, _, _) => throw new PermanentJobException("private text") { Reason = "closed" });
            erp.Event<OrderChanged>("normal").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
        }, new Dictionary<string, string?> { ["Portaqor:Callers:erp:KeyHashes"] = Hash(Key) }, runsJobs: true);
        var invalid = await world.SendAsync("erp", "private", "{}", ("X-Key", Key));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid"), (invalid.Status, invalid.Code));
        Assert.False(invalid.Body.TryGetProperty("errors", out _));
        var ordinary = await world.SendAsync("erp", "normal", "{}", ("X-Key", Key));
        Assert.NotEmpty(ordinary.Body.GetProperty("errors").EnumerateObject());
        var large = $$"""{"number":"{{new string('x', 1024)}}","eventId":"e-2"}""";
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await world.SendAsync("erp", "private", large, ("X-Key", Key))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.SendAsync("erp", "private", large, ("X-Key", "wrong"))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "normal", large, ("X-Key", Key))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "private", Body, ("X-Key", Key))).Status);
        await world.WaitForJobsAsync("failed", 1);
        Assert.False(await world.ScalarAsync<bool>("SELECT EXISTS (SELECT FROM portaqor.job_timeline WHERE detail::text LIKE '%private text%' OR detail::text LIKE '%closed%')"));
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused_however_it_arrives()
    {
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:BodyKb"] = "10" });
        var large = $$"""{"number":"{{new string('x', 10 * 1024)}}","eventId":"e-1"}""";

        var withLength = await world.SendAsync("erp", "order.changed", large, ("X-Key", Key));
        var inPieces = await world.SendAsync("/v1/hooks/erp/order.changed", new Chunks(large), [("X-Key", Key)]);

        Assert.All([withLength, inPieces], answer => Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "too_large"), (answer.Status, answer.Code)));
        Assert.Equal((0, 0), await world.CountAsync());
        Assert.Equal([RefusalReason.Size, RefusalReason.Size], world.Journal.Refusals.Select(refusal => refusal.Reason));
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("/v1/hooks/erp/order.changed", new Chunks(Body), [("X-Key", Key)])).Status);
    }

    [Theory]
    // The limit of this caller allows the body, so only the wrong key can stop it.
    [InlineData("erp", "wrong")]
    [InlineData("nobody", Key)]
    public async Task A_large_body_with_a_wrong_key_is_refused_before_it_is_read(string caller, string key)
    {
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:BodyKb"] = "102400" });
        using var client = new TcpClient();
        await client.ConnectAsync(world.Product.Url.Host, world.Product.Url.Port, RiftWorld.Token);
        var stream = client.GetStream();
        var length = caller == "erp" ? 100 * 1024 * 1024 : 1000;

        // Only the headers. A server that waits for the body does not answer.
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /v1/hooks/{caller}/order.changed HTTP/1.1\r\nHost: x\r\nX-Key: {key}\r\nContent-Length: {length}\r\n\r\n"), RiftWorld.Token);
        var buffer = new byte[4096];
        var count = await stream.ReadAsync(buffer, RiftWorld.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), RiftWorld.Token);

        Assert.StartsWith("HTTP/1.1 401", Encoding.ASCII.GetString(buffer, 0, count), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_encoded_body_and_a_query_string_are_refused()
    {
        await using var world = await StartAsync();

        var encoded = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key), ("Content-Encoding", "gzip"));
        var query = await world.SendAsync("/v1/hooks/erp/order.changed?key=" + Key, new StringContent(Body), [("X-Key", Key)]);

        Assert.Equal((HttpStatusCode.UnsupportedMediaType, "wrong_type"), (encoded.Status, encoded.Code));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid"), (query.Status, query.Code));
        Assert.Equal((0, 0), await world.CountAsync());
        // The web server's own line about each request has the whole address. It is not Portaqor's, and at the usual level nobody writes it.
        Assert.DoesNotContain(world.Product.Logs.Entries, line => line.Contains(Key, StringComparison.Ordinal) && !line.Contains("Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_the_transaction_there_is_no_event_no_job_and_no_acknowledgement()
    {
        await using var world = await StartAsync();
        // The job is the second statement, so the event is already written when it fails.
        await world.ExecuteAsync("ALTER TABLE portaqor.job ADD CONSTRAINT fails CHECK (job_type <> 'hook:erp:order.changed')");

        var answer = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));

        Assert.Equal((HttpStatusCode.InternalServerError, "failed"), (answer.Status, answer.Code));
        Assert.Equal((0, 0), await world.CountAsync());
        await world.ExecuteAsync("ALTER TABLE portaqor.job DROP CONSTRAINT fails");
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key))).Status);
        Assert.Equal((1, 1), await world.CountAsync());
    }

    [Fact]
    public async Task Too_many_calls_get_503_with_a_time_to_wait()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await StartAsync(new() { ["Portaqor:Callers:erp:PerMinute"] = "2" }, time);
        for (var number = 1; number <= 2; number++) Assert.Equal(HttpStatusCode.Accepted, (await Send(number)).Status);

        time.Advance(TimeSpan.FromSeconds(20));
        var refused = await Send(3);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable"), (refused.Status, refused.Code));
        Assert.InRange(refused.RetryAfter!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(40));
        // Another caller has a limit of its own.
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("shop", "order.changed", Body, ("X-Key", OtherKey))).Status);
        time.Advance(TimeSpan.FromSeconds(41));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(3)).Status);
        Assert.Equal(RefusalReason.Limit, Assert.Single(world.Journal.Refusals).Reason);

        Task<Answer> Send(int number) => world.SendAsync("erp", "order.changed", $$"""{"number":"A-1","eventId":"e-{{number}}"}""", ("X-Key", Key));
    }

    [Fact]
    public async Task Without_a_free_connection_or_a_database_the_answer_is_503()
    {
        await using var world = await StartAsync(services: services => services.AddSingleton<IJobStarter, NoDatabase>());

        var answer = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable"), (answer.Status, answer.Code));
        Assert.True(answer.RetryAfter > TimeSpan.Zero);
        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Fact]
    public async Task An_environment_that_was_not_checked_takes_no_events()
    {
        await using var world = await StartAsync();
        var state = world.Product.Services.GetRequiredService<StartupState>();
        state.Complete(world.Product.Services.GetRequiredService<Configuration.SiteRegistry>().Environments);

        var answer = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        state.Complete([]);
        Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key))).Status);
    }

    [Fact]
    public async Task The_answer_is_protected_like_every_other()
    {
        await using var world = await StartAsync();
        using var client = new HttpClient();
        using var response = await client.PostAsync(new Uri(world.Product.Url, "/v1/hooks/erp/order.changed"), new StringContent(Body), RiftWorld.Token);

        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        using var get = await client.GetAsync(new Uri(world.Product.Url, "/v1/hooks/erp/order.changed"), RiftWorld.Token);
        Assert.False(get.IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_caller_that_does_not_exist_takes_as_long_as_a_wrong_key()
    {
        await using var world = await StartAsync();
        Dictionary<string, List<double>> times = new() { ["erp"] = [], ["nobody"] = [] };

        // One after the other, so that whatever else the machine does hits both alike.
        for (var count = 0; count < 200; count++)
        {
            foreach (var (caller, list) in times)
            {
                var start = Stopwatch.GetTimestamp();
                await world.SendAsync(caller, "order.changed", Body, ("X-Key", "wrong"));
                list.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        // Rough, because the machine is shared. The two do the same steps.
        Assert.InRange(times["nobody"].Order().ElementAt(100) / times["erp"].Order().ElementAt(100), 0.33, 3);
    }

    private static string Hash(string key) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";

    private Task<RiftWorld> StartAsync(Dictionary<string, string?>? settings = null, TimeProvider? time = null, Action<IServiceCollection>? services = null)
    {
        var all = new Dictionary<string, string?> { ["Portaqor:Callers:erp:KeyHashes:0"] = Hash(Key), ["Portaqor:Callers:shop:KeyHashes"] = Hash(OtherKey) };
        foreach (var (key, value) in settings ?? []) all[key] = value;
        return RiftWorld.StartAsync(postgres, p =>
        {
            var erp = p.Caller("erp", CallerSignIn.ApiKey("X-Key"));
            erp.Event<OrderChanged>("order.changed").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
            erp.Event<OrderChanged>("order.closed").EventIdHeader("X-Event").Handle((_, _, _) => Task.CompletedTask);
            var shop = p.Caller("shop", CallerSignIn.ApiKey("X-Key"));
            shop.Event<OrderChanged>("order.changed").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
            shop.Event<OrderChanged>("shop.only").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
        }, all, time, services);
    }

    /// <summary>A body without a length.</summary>
    private sealed class Chunks(string text) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var part in Encoding.UTF8.GetBytes(text).Chunk(1000)) await stream.WriteAsync(part);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class NoDatabase : IJobStarter
    {
        public void Add(UnitOfWork work, JobStart start) => throw new PortaqorException(ErrorCode.Unavailable, "No connection is free.");

        public Task CheckLimitAsync(Calls.CallState call, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
