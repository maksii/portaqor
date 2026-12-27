using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Bodies of incoming calls that stand still or break off, from senders that nothing has proven. Real sockets, as such a sender uses them.</summary>
public sealed class HookBodyTests(PostgresFixture postgres)
{
    private const string Key = "erp-key-0123456789-0123456789-0123456789";
    private const int Megabyte = 1024 * 1024;
    private static readonly string Secret = "whsec_" + Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Stalled_bodies_from_many_addresses_do_not_keep_a_signed_sender_out()
    {
        await using var world = await StartAsync();
        var almost = new byte[Megabyte - 1];
        var stalled = new List<Socket>();
        try
        {
            // Four addresses, each with its sixteenth of the budget, hold together the quarter that the signing caller has.
            for (var address = 0; address < 4; address++)
            {
                for (var number = 0; number < 16; number++) stalled.Add(await SendAsync(world, $"127.0.0.{10 + address}", Megabyte, almost));
            }

            // Every one of them has been read as far as it came when its socket has no more to send.
            for (var number = 0; number < 20; number++)
            {
                Assert.Equal(HttpStatusCode.Accepted, (await DeliverAsync(world, $"small-{number}", 0)).Status);
                Assert.Equal(HttpStatusCode.Accepted, (await DeliverAsync(world, $"large-{number}", 900_000)).Status);
                Assert.Equal(HttpStatusCode.Accepted, (await world.SendAsync("erp", "order.changed", $$"""{"number":"A-1","eventId":"k-{{number}}"}""", ("X-Key", Key))).Status);
            }

            // Nobody has proven to be the caller, so nothing is counted against it.
            Assert.DoesNotContain(world.Journal.Refusals, refusal => refusal.Reason is RefusalReason.Content or RefusalReason.Unavailable);
            // Staff see that bodies in the name of the caller were given up.
            Assert.Contains(world.Journal.Refusals, refusal => refusal.Reason is RefusalReason.NoRoom);
        }
        finally
        {
            foreach (var socket in stalled) socket.Dispose();
        }
    }

    [Fact]
    public async Task A_body_that_stands_still_past_the_deadline_leaves_no_error_and_counts_against_nobody()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await StartAsync(time);

        // Of a signed caller, who is nobody yet, and of a caller with a key.
        foreach (var (caller, header) in new[] { ("standard", Signed("x")), ("erp", $"X-Key: {Key}\r\n") })
        {
            using var socket = await SendAsync(world, "127.0.0.1", Megabyte, new byte[900_000], caller, header);
            var answer = ReadToEndAsync(socket);
            await Eventually.PassesAsync(() =>
            {
                time.Advance(TimeSpan.FromSeconds(5));
                Assert.True(answer.IsCompleted);
                return Task.CompletedTask;
            });
            Assert.StartsWith("HTTP/1.1 503", await answer, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(world.Product.Logs.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) || entry.StartsWith("Critical", StringComparison.Ordinal));
        // The caller with a key is checked, so staff hear that its call did not arrive. The other one is anybody.
        var refused = Assert.Single(world.Journal.Refusals);
        Assert.Equal(RefusalReason.Unavailable, refused.Reason);
    }

    [Fact]
    public async Task A_broken_off_body_of_a_sender_that_nothing_has_proven_is_not_counted_against_the_caller()
    {
        await using var world = await StartAsync();
        for (var number = 0; number < 3; number++)
        {
            using var socket = await SendAsync(world, "127.0.0.1", 1000, "{\"num"u8.ToArray());
            // Only once the body is being read: what ends before that is a request that was given up, about which nothing is said.
            await Task.Delay(TimeSpan.FromMilliseconds(300), Token);
            socket.Shutdown(SocketShutdown.Send);
            await ReadToEndAsync(socket);
        }

        await Eventually.TrueAsync(() => world.Product.Logs.Entries.Count(entry => entry.Contains("An incoming call was not accepted", StringComparison.Ordinal)) == 3);
        Assert.Empty(world.Journal.Refusals);
        Assert.All(
            world.Product.Logs.Entries.Where(entry => entry.Contains("An incoming call was not accepted", StringComparison.Ordinal)),
            entry => Assert.StartsWith("Information", entry, StringComparison.Ordinal));
        Assert.DoesNotContain(world.Product.Logs.Entries, entry => entry.Contains("BadHttpRequestException", StringComparison.Ordinal) && !entry.StartsWith("Information", StringComparison.Ordinal) && !entry.StartsWith("Debug", StringComparison.Ordinal));
    }

    private Task<RiftWorld> StartAsync(TimeProvider? time = null) => RiftWorld.StartAsync(postgres, p =>
    {
        p.Caller("standard", CallerSignIn.StandardWebhooks()).Event<OrderChanged>("order.changed").Handle((_, _, _) => Task.CompletedTask);
        p.Caller("erp", CallerSignIn.ApiKey("X-Key")).Event<OrderChanged>("order.changed").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
    }, new()
    {
        // macOS only assigns 127.0.0.1. Let the loopback connection forward the test senders' addresses there.
        ["Portaqor:Proxy:None"] = OperatingSystem.IsMacOS() ? null : "true",
        ["Portaqor:Proxy:KnownProxies:0"] = OperatingSystem.IsMacOS() ? "127.0.0.1" : null,
        ["Portaqor:Callers:standard:Secrets:0"] = Secret,
        ["Portaqor:Callers:erp:KeyHashes:0"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key))),
    }, time);

    private static Task<Answer> DeliverAsync(RiftWorld world, string id, int padding)
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var body = $$"""{"number":"{{id}}","pad":"{{new string('x', padding)}}"}""";
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(Secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{id}.{at}.{body}")));
        return world.SendAsync("standard", "order.changed", body, ("webhook-id", id), ("webhook-timestamp", at), ("webhook-signature", "v1," + signature));
    }

    /// <summary>The headers of a signature that nobody can check before the body is there.</summary>
    private static string Signed(string id) =>
        $"webhook-id: {id}\r\nwebhook-timestamp: {DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\r\nwebhook-signature: v1,{Convert.ToBase64String(new byte[32])}\r\n";

    /// <summary>Sends the headers and a part of the body from one sender, and leaves the rest.</summary>
    private static async Task<Socket> SendAsync(RiftWorld world, string from, int announced, byte[] part, string caller = "standard", string? headers = null)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (OperatingSystem.IsMacOS()) headers = $"X-Forwarded-For: {from}\r\n{headers ?? Signed("x")}";
        else socket.Bind(new IPEndPoint(IPAddress.Parse(from), 0));
        await socket.ConnectAsync(IPAddress.Loopback, world.Product.Url.Port, Token);
        var head = $"POST /v1/hooks/{caller}/order.changed HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: {announced}\r\n{headers ?? Signed("x")}\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(head), Token);
        for (var sent = 0; sent < part.Length;) sent += await socket.SendAsync(part.AsMemory(sent), Token);
        return socket;
    }

    /// <summary>What the server answers until it closes.</summary>
    private static async Task<string> ReadToEndAsync(Socket socket)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            for (int count; (count = await socket.ReceiveAsync(buffer, Token)) > 0;) text.Append(Encoding.ASCII.GetString(buffer, 0, count));
        }
        catch (SocketException)
        {
            // It reset the connection, after what it had to say.
        }

        return text.ToString();
    }
}
