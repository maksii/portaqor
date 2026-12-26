using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Strangers against the incoming calls, and what staff see of them.</summary>
public sealed class HookAttackTests(PostgresFixture postgres)
{
    private const string Key = "erp-key-0123456789-0123456789-0123456789";
    private const string Body = """{"number":"A-1","eventId":"e-1"}""";
    private static readonly string Secret = "whsec_" + Convert.ToBase64String("0123456789-0123456789-0123456789"u8);

    private static CancellationToken Token => RiftWorld.Token;

    private Task<RiftWorld> StartAsync() => RiftWorld.StartAsync(postgres, Register, Settings());

    private static void Register(PortaqorBuilder p)
    {
        p.Caller("erp", CallerSignIn.ApiKey("X-Key")).Event<OrderChanged>("order.changed").EventId(order => order.EventId).Handle((_, _, _) => Task.CompletedTask);
        p.Caller("signed", CallerSignIn.StandardWebhooks()).Event<OrderChanged>("order.changed").Handle((_, _, _) => Task.CompletedTask);
    }

    private static Dictionary<string, string?> Settings() => new()
    {
        ["Portaqor:Callers:erp:KeyHashes:0"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key))),
        ["Portaqor:Callers:signed:Secrets:0"] = Secret,
    };

    [Fact]
    public async Task Bodies_that_never_arrive_take_nothing_from_other_calls()
    {
        await using var world = await StartAsync();
        var clients = new List<TcpClient>();
        try
        {
            for (var number = 0; number < 140; number++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(world.Product.Url.Host, world.Product.Url.Port, Token);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                    $"POST /v1/hooks/signed/order.changed HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: {1024 * 1024}\r\n"
                    + $"webhook-id: m{number}\r\nwebhook-timestamp: {Now}\r\nwebhook-signature: v1,{Convert.ToBase64String(new byte[32])}\r\n\r\n"), Token);
            }

            // The calls must pass while the others are held, and nothing tells from outside that all of them are being read.
            await Task.Delay(TimeSpan.FromSeconds(1), Token);

            var keyed = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));
            var signed = await SignedAsync(world, Body);

            Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (keyed.Status, signed.Status));
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [Fact]
    public async Task Staff_see_which_caller_and_site_is_refused_and_every_line_says_so()
    {
        await using var world = await RiftWorld.StartAsync(postgres, Register, new ProductOptions { Settings = Settings() });

        var wrong = await world.SendAsync("erp", "order.changed", Body, ("X-Key", "wrong"));
        var empty = await world.SendAsync("erp", "order.changed", """{"number":"A-1"}""", ("X-Key", Key));
        var taken = await world.SendAsync("erp", "order.changed", Body, ("X-Key", Key));

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest, HttpStatusCode.Accepted), (wrong.Status, empty.Status, taken.Status));
        await Eventually.PassesAsync(
            async () => Assert.Equal(
                "main customers Caller (erp) 1, main customers Content (erp) 1",
                await world.ScalarAsync<object>("SELECT string_agg(concat_ws(' ', environment, site, reason, calls), ', ' ORDER BY reason) FROM portaqor.refusal_count")),
            TimeSpan.FromSeconds(20));
        var lines = world.Product.Logs.Entries.Where(line => line.Contains("Portaqor.Rift", StringComparison.Ordinal) && line.Contains(wrong.Reference, StringComparison.Ordinal)
            || line.Contains(empty.Reference, StringComparison.Ordinal) || line.Contains("The caller erp sent", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count >= 3, world.Product.Logs.ToString());
        Assert.All(lines, line =>
        {
            foreach (var part in (string[])["customers", "main", "erp"]) Assert.Contains(part, line, StringComparison.Ordinal);
        });
        Assert.All(lines.Where(line => line.Contains("Portaqor.Rift", StringComparison.Ordinal)), line =>
        {
            foreach (var part in (string[])["Environment=main", "Site=customers", "Originator=system:erp", "Caller=erp", "Event=order.changed"]) Assert.Contains(part, line, StringComparison.Ordinal);
        });
    }

    private static string Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static Task<Answer> SignedAsync(RiftWorld world, string body)
    {
        var at = Now;
        var signature = HMACSHA256.HashData(Convert.FromBase64String(Secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"s-1.{at}.{body}"));
        return world.SendAsync("signed", "order.changed", body, ("webhook-id", "s-1"), ("webhook-timestamp", at), ("webhook-signature", "v1," + Convert.ToBase64String(signature)));
    }
}
