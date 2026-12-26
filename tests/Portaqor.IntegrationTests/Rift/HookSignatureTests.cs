using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Admin;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Standard Webhooks and other HMAC signatures. The signatures here are computed by the test and not by the product.</summary>
public sealed class HookSignatureTests(PostgresFixture postgres)
{
    private const string Body = """{"number":"A-1","eventId":"e-1"}""";
    private const string ProviderSecret = "secret-of-the-provider";
    private static readonly string First = Secret(1);
    private static readonly string Second = Secret(2);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private string Now => Seconds(TimeSpan.Zero);

    [Fact]
    public async Task A_message_signed_with_either_secret_is_accepted()
    {
        await using var world = await StartAsync();

        var first = await SendAsync(world, "msg-1", Now, Body, Sign(First, "msg-1", Now, Body));
        var second = await SendAsync(world, "msg-2", Now, Body, Sign(Second, "msg-2", Now, Body));
        // A sender that changes its secret signs with both. Portaqor may know only one of them.
        var both = await SendAsync(world, "msg-3", Now, Body, $"v1a,xyz {Sign(Secret(3), "msg-3", Now, Body)} {Sign(Second, "msg-3", Now, Body)}");

        Assert.All([first, second, both], answer => Assert.Equal(HttpStatusCode.Accepted, answer.Status));
        Assert.Equal((3, 3), await world.CountAsync());
        Assert.Equal("msg-1", await world.ScalarAsync<string>("SELECT event_id FROM portaqor.incoming_event WHERE reference = $1 AND event <> ''", first.Reference));
    }

    [Fact]
    public async Task A_forged_message_is_refused()
    {
        await using var world = await StartAsync();
        var signature = Sign(First, "msg-1", Now, Body);

        Answer[] answers =
        [
            await SendAsync(world, "msg-1", Now, Body.Replace("A-1", "A-2", StringComparison.Ordinal), signature),
            await SendAsync(world, "msg-1", Now, Body + " ", signature),
            await SendAsync(world, "msg-1", Now, Body.Replace(":", ": ", StringComparison.Ordinal), signature),
            await SendAsync(world, "msg-1", Seconds(TimeSpan.FromSeconds(1)), Body, signature),
            await SendAsync(world, "msg-2", Now, Body, signature),
            await SendAsync(world, "msg-1", Now, Body, Sign(Secret(3), "msg-1", Now, Body)),
            await SendAsync(world, "msg-1", Now, Body, signature["v1,".Length..]),
            await SendAsync(world, "msg-1", Now, Body, "v1," + Convert.ToBase64String(new byte[32])),
            await SendAsync(world, "msg-1", Now, Body, ""),
        ];

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Unauthorized, answer.Status));
        Assert.Equal((0, 0), await world.CountAsync());
    }

    [Fact]
    public async Task An_old_message_and_one_from_the_future_are_refused()
    {
        await using var world = await StartAsync();

        foreach (var (minutes, expected) in ((double, HttpStatusCode)[])[(-5.1, HttpStatusCode.Unauthorized), (5.1, HttpStatusCode.Unauthorized), (-4.9, HttpStatusCode.Accepted), (4.9, HttpStatusCode.Accepted)])
        {
            var (id, at) = ($"msg{minutes}", Seconds(TimeSpan.FromMinutes(minutes)));
            Assert.Equal(expected, (await SendAsync(world, id, at, Body, Sign(First, id, at, Body))).Status);
        }

        foreach (var at in (string[])["-1", "1e9", " 5", "99999999999999999999", "9999999999999"])
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(world, "msg", at, Body, Sign(First, "msg", at, Body))).Status);
    }

    [Fact]
    public async Task The_same_signed_message_does_nothing_the_second_time()
    {
        await using var world = await StartAsync();
        var signature = Sign(First, "msg-1", Now, Body);

        var first = await SendAsync(world, "msg-1", Now, Body, signature);
        var again = await SendAsync(world, "msg-1", Now, Body, signature);

        Assert.Equal((HttpStatusCode.Accepted, first.Reference), (again.Status, again.Reference));
        Assert.Equal((1, 1), await world.CountAsync());
    }

    /// <summary>No usual signature covers the address, so somebody with a copy of one request can post it to any event of the caller.</summary>
    [Fact]
    public async Task A_signed_message_sent_to_the_address_of_another_event_does_nothing()
    {
        await using var world = await StartAsync();
        var signature = Sign(First, "msg-1", Now, Body);
        var first = await SendAsync(world, "msg-1", Now, Body, signature);
        var copy = await SendAsync(world, "standard", "order.cancelled", Body, ("webhook-id", "msg-1"), ("webhook-timestamp", Now), ("webhook-signature", signature));
        // The ID belongs to the message, so it stays used also when the message is signed again with another time.
        var later = Seconds(TimeSpan.FromSeconds(30));
        var again = await SendAsync(world, "standard", "order.cancelled", Body, ("webhook-id", "msg-1"), ("webhook-timestamp", later), ("webhook-signature", Sign(First, "msg-1", later, Body)));
        Assert.All([copy, again], answer => Assert.Equal((HttpStatusCode.Accepted, first.Reference), (answer.Status, answer.Reference)));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        // With another signature, for each place where the ID can be.
        foreach (var (body, from, to, id) in ((string, string, string, string?)[])[
            ("""{"number":"A-2","eventId":"e-2"}""", "field", "other", null), ("""{"number":"A-3","eventId":"e-3"}""", "header", "other", "e-3"),
            ("""{"number":"A-4","eventId":"e-4"}""", "other", "header", "e-4")])
        {
            (string, string)[] headers = [("X-Signature", Hex(body)), .. id is null ? Array.Empty<(string, string)>() : [("X-Event", id)]];
            var sent = await SendAsync(world, "provider", from, body, headers);
            var moved = await SendAsync(world, "provider", to, body, headers);
            Assert.Equal((HttpStatusCode.Accepted, sent.Reference), (moved.Status, moved.Reference));
        }

        Assert.Equal(4, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        Assert.Contains("order.cancelled has the signed content of a message that was received as order.changed", world.Product.Logs.ToString(), StringComparison.Ordinal);

        // What a sender repeats to the same event is counted on the event that staff see, and nothing else is listed.
        await SendAsync(world, "msg-1", Now, Body, signature);
        Assert.Equal((4L, 1L), (await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.incoming_event WHERE event <> ''"),
            await world.ScalarAsync<long>("SELECT duplicates::bigint FROM portaqor.incoming_event WHERE event <> '' AND event_id = 'msg-1'")));
    }

    [Theory]
    [InlineData("webhook-id")]
    [InlineData("webhook-timestamp")]
    [InlineData("webhook-signature")]
    public async Task A_header_that_appears_twice_or_not_at_all_is_refused(string name)
    {
        await using var world = await StartAsync();
        (string Name, string Value)[] right = [("webhook-id", "msg-1"), ("webhook-timestamp", Now), ("webhook-signature", Sign(First, "msg-1", Now, Body))];

        var twice = await world.SendLinesAsync("/v1/hooks/standard/order.changed", Body, [.. right, right.Single(header => header.Name == name)]);
        var missing = await SendAsync(world, "standard", "order.changed", Body, [.. right.Where(header => header.Name != name)]);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (twice, missing.Status));
        Assert.Equal(HttpStatusCode.Accepted, await world.SendLinesAsync("/v1/hooks/standard/order.changed", Body, right));
    }

    [Fact]
    public async Task A_provider_with_its_own_signature_is_accepted_and_a_forged_one_refused()
    {
        await using var world = await StartAsync();

        var right = await SendAsync(world, "provider", "field", Body, ("X-Signature", Hex(Body)));
        var changed = await SendAsync(world, "provider", "field", Body.Replace("A-1", "A-2", StringComparison.Ordinal), ("X-Signature", Hex(Body)));
        var shorter = await SendAsync(world, "provider", "field", Body, ("X-Signature", Hex(Body)[..32]));
        var broken = await SendAsync(world, "provider", "field", Body, ("X-Signature", "no hex"));
        var none = await SendAsync(world, "provider", "field", Body);
        var twice = await world.SendLinesAsync("/v1/hooks/provider/field", Body, ("X-Signature", Hex(Body)), ("X-Signature", Hex(Body)));

        Assert.Equal(HttpStatusCode.Accepted, right.Status);
        Assert.All([changed.Status, shorter.Status, broken.Status, none.Status, twice], status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal((1, 1), await world.CountAsync());
        Assert.DoesNotContain(ProviderSecret, world.Product.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unsigned_event_id_cannot_make_an_old_call_new()
    {
        await using var world = await StartAsync();

        var first = await SendAsync(world, "provider", "header", Body, ("X-Signature", Hex(Body)), ("X-Event", "e-1"));
        var replayed = await SendAsync(world, "provider", "header", Body, ("X-Signature", Hex(Body)), ("X-Event", "e-2"));

        Assert.Equal((HttpStatusCode.Accepted, first.Reference), (replayed.Status, replayed.Reference));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
    }

    [Fact]
    public async Task A_part_of_the_signed_text_is_no_new_event_id()
    {
        await using var world = await StartAsync();
        var at = Now;
        var signature = Hex($"e-1.{at}.{Body}");

        var first = await Timed("e-1", at, signature);
        // All of these stand in the signed text, and none of them is what the provider meant.
        foreach (var id in (string[])["1", "e", at, at[..3]]) Assert.Equal(first.Reference, (await Timed(id, at, signature)).Reference);
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        // Staff see the one delivery once, and how often it was sent again.
        var listed = await new AdminQueries(world.Product.Services.GetRequiredService<IDatabase>()).IncomingAsync(new ListFilter(), TestContext.Current.CancellationToken);
        var row = Assert.Single(listed.Rows);
        Assert.Equal(("timed", "e-1", 4L), (row.Text("event"), row.Text("event_id"), row.Number("duplicates")));

        // The provider sends the same event again and signs it with a new time.
        var later = Seconds(TimeSpan.FromSeconds(30));
        var again = await Timed("e-1", later, Hex($"e-1.{later}.{Body}"));
        Assert.Equal((HttpStatusCode.Accepted, first.Reference), (again.Status, again.Reference));
        Assert.Equal(1, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));
        // Every row names the job that exists.
        Assert.Equal(0, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.incoming_event e WHERE NOT EXISTS (SELECT 1 FROM portaqor.job j WHERE j.id = e.job_id)"));

        var other = await Timed("e-9", at, Hex($"e-9.{at}.{Body}"));
        Assert.NotEqual(first.Reference, other.Reference);
        Assert.Equal(2, await world.ScalarAsync<long>("SELECT count(*) FROM portaqor.job"));

        // An exact copy of the second message, with an ID that nobody has used.
        Assert.Equal(first.Reference, (await Timed(later, later, Hex($"e-1.{later}.{Body}"))).Reference);

        async Task<Answer> Timed(string id, string time, string signed)
        {
            // The function of the registration takes the real ID from another header, as a provider's documentation would say.
            var answer = await SendAsync(world, "provider", "timed", Body, ("X-Signature", signed), ("X-Prefix", $"e-{(signed == Hex($"e-9.{time}.{Body}") ? "9" : "1")}.{time}."), ("X-Time", time), ("X-Event", id));
            Assert.Equal(HttpStatusCode.Accepted, answer.Status);
            return answer;
        }
    }

    [Fact]
    public async Task A_time_outside_the_signed_text_or_too_old_refuses()
    {
        await using var world = await StartAsync();

        var unsigned = await SendAsync(world, "provider", "field", Body, ("X-Signature", Hex(Body)), ("X-Time", Now));
        var old = Seconds(TimeSpan.FromMinutes(-6));
        var late = await SendAsync(world, "provider", "field", Body, ("X-Signature", Hex($"{old}.{Body}")), ("X-Prefix", $"{old}."), ("X-Time", old));
        var right = await SendAsync(world, "provider", "field", Body, ("X-Signature", Hex($"{Now}.{Body}")), ("X-Prefix", $"{Now}."), ("X-Time", Now));

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Accepted), (unsigned.Status, late.Status, right.Status));
    }

    private static string Secret(byte seed) => "whsec_" + Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());

    private static string Sign(string secret, string id, string timestamp, string body) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}")));

    private static string Hex(string text) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ProviderSecret), Encoding.UTF8.GetBytes(text)));

    private static Task<Answer> SendAsync(RiftWorld world, string id, string timestamp, string body, string signature) =>
        SendAsync(world, "standard", "order.changed", body, ("webhook-id", id), ("webhook-timestamp", timestamp), ("webhook-signature", signature));

    private static Task<Answer> SendAsync(RiftWorld world, string caller, string @event, string body, params (string, string)[] headers) => world.SendAsync(caller, @event, body, headers);

    private static SignatureParts? Read(IDictionary<string, StringValues> headers)
    {
        if (!headers.TryGetValue("X-Signature", out var signature)) return null;
        DateTimeOffset? at = headers.TryGetValue("X-Time", out var time) ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(time.ToString(), CultureInfo.InvariantCulture)) : null;
        // Throws for a text that is no hex, as consumer code does.
        return new SignatureParts(Convert.FromHexString(signature.ToString()), headers.TryGetValue("X-Prefix", out var prefix) ? prefix.ToString() : "", at);
    }

    private string Seconds(TimeSpan from) => (_time.GetUtcNow() + from).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private Task<RiftWorld> StartAsync() => RiftWorld.StartAsync(postgres, p =>
    {
        var standard = p.Caller("standard", CallerSignIn.StandardWebhooks());
        standard.Event<OrderChanged>("order.changed").Handle((_, _, _) => Task.CompletedTask);
        standard.Event<OrderChanged>("order.cancelled").Handle((_, _, _) => Task.CompletedTask);
        var provider = p.Caller("provider", CallerSignIn.HmacSha256(Read));
        provider.Event<OrderChanged>("field").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
        provider.Event<OrderChanged>("header").EventIdHeader("X-Event").Handle((_, _, _) => Task.CompletedTask);
        provider.Event<OrderChanged>("other").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
        provider.Event<OrderChanged>("timed").EventIdHeader("X-Event").Handle((_, _, _) => Task.CompletedTask);
    }, new() { ["Portaqor:Callers:standard:Secrets:0"] = First, ["Portaqor:Callers:standard:Secrets:1"] = Second, ["Portaqor:Callers:provider:Secrets"] = ProviderSecret }, _time);
}
