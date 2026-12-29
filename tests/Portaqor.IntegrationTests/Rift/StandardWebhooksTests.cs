using System.Globalization;
using System.Net;
using Portaqor.TestKit;
using StandardWebhooks;
using StandardWebhooks.Exceptions;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Both directions against the library that the authors of Standard Webhooks publish, so that neither side is only our own reading of it.</summary>
public sealed class StandardWebhooksTests(PostgresFixture postgres)
{
    private const string Endpoint = "Portaqor:WebhookEndpoints:erp:";
    private static readonly string First = Secret(1);
    private static readonly string Second = Secret(2);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_published_library_verifies_what_Portaqor_sends()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        await using var world = await RiftWorld.StartAsync(postgres, p =>
        {
            p.Webhook<CaseClosed>("case.closed");
            p.Operation<None, None>("close").WithoutRecord("test").Allow(Rule.SignedIn()).Handle(async (context, _, token) =>
            {
                await context.Webhooks.SendAsync(new CaseClosed(Guid.NewGuid(), "Grüße <b>\u2028 😀"), token);
                return None.Value;
            });
        }, new Dictionary<string, string?>
        {
            [Endpoint + "Url"] = new Uri(receiver.Url, "/hook").AbsoluteUri, [Endpoint + "AllowedNetworks:0"] = "127.0.0.0/8", [Endpoint + "Types:0"] = "case.closed",
            [Endpoint + "Secrets:0"] = First, [Endpoint + "Secrets:1"] = Second,
        }, runsJobs: true);
        using var client = world.Product.Client(world.Dataverse.Add("contact", new { firstname = "Ada" }));
        client.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var answer = await client.PostAsJsonAsync("/v1/customers/operations/close", new { }, Token);
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync(Token));

        var request = (await receiver.WaitForAsync(1)).Single();
        var headers = new WebHeaderCollection();
        foreach (var name in (string[])["webhook-id", "webhook-timestamp", "webhook-signature"]) headers.Add(name, request.Headers[name]);
        // A receiver knows one secret. Either of the two must do, or a secret could not be changed.
        new Webhook(First).Verify(request.Text, headers);
        new Webhook(Second).Verify(request.Text, headers);
        Assert.Throws<WebhookVerificationException>(() => new Webhook(Secret(3)).Verify(request.Text, headers));
        Assert.Throws<WebhookVerificationException>(() => new Webhook(First).Verify(request.Text.Replace("case.closed", "case.opened", StringComparison.Ordinal), headers));
    }

    [Fact]
    public async Task A_caller_can_tighten_the_allowed_difference_between_clocks()
    {
        await using var world = await RiftWorld.StartAsync(postgres,
            p => p.Caller("erp", CallerSignIn.StandardWebhooks()).Event<OrderChanged>("order.changed").Handle((_, _, _) => Task.CompletedTask),
            new Dictionary<string, string?> { ["Portaqor:Callers:erp:Secrets"] = First, ["Portaqor:Callers:erp:SignatureWindow"] = "00:00:30" });
        const string body = """{"number":"A-1"}""";
        var earlier = DateTimeOffset.UtcNow.AddMinutes(-1);
        var signature = new Webhook(First).Sign("msg-1", earlier, body);
        var refused = await world.SendAsync("erp", "order.changed", body,
            ("webhook-id", "msg-1"), ("webhook-timestamp", earlier.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)), ("webhook-signature", signature));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
    }

    [Fact]
    public async Task Portaqor_accepts_what_the_published_library_signs()
    {
        await using var world = await RiftWorld.StartAsync(postgres,
            p => p.Caller("erp", CallerSignIn.StandardWebhooks()).Event<OrderChanged>("order.changed").Handle((_, _, _) => Task.CompletedTask),
            new Dictionary<string, string?> { ["Portaqor:Callers:erp:Secrets"] = First });
        const string body = """{"number":"Grüße 😀 \u2028"}""";

        async Task<HttpStatusCode> SendAsync(string secret, string id, string sent)
        {
            var now = DateTimeOffset.UtcNow;
            var signature = new Webhook(secret).Sign(id, now, body);
            return (await world.SendAsync("erp", "order.changed", sent,
                ("webhook-id", id), ("webhook-timestamp", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)), ("webhook-signature", signature))).Status;
        }

        Assert.Equal(HttpStatusCode.Accepted, await SendAsync(First, "msg-1", body));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(Second, "msg-2", body));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(First, "msg-3", body.Replace("Gr", "gr", StringComparison.Ordinal)));
    }

    private static string Secret(byte seed) => "whsec_" + Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());
}
