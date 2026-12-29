using System.Net;
using System.Text;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Rift;

public sealed class HookRelayTests
{
    private const string Path = "/v1/hooks/dataverse/changed";

    [Theory]
    [InlineData("POST", "/other", "application/json", HttpStatusCode.NotFound)]
    [InlineData("POST", Path, "text/html", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("PUT", Path, "application/json", HttpStatusCode.MethodNotAllowed)]
    public async Task Only_the_configured_JSON_webhook_is_relayed(string method, string path, string mediaType, HttpStatusCode expected)
    {
        await using var target = await FakeReceiver.StartAsync();
        await using var relay = await HookRelay.StartAsync();
        relay.Target = target.Url;
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(relay.Url, path)) { Content = new StringContent("{}", Encoding.UTF8, mediaType) };

        using var answer = await client.SendAsync(request, RiftWorld.Token);

        Assert.Equal(expected, answer.StatusCode);
        Assert.Empty(target.Requests);
        Assert.Empty(relay.Deliveries);
    }

    [Fact]
    public async Task A_lost_answer_keeps_the_exact_JSON_bytes_and_delivery_headers()
    {
        await using var target = await FakeReceiver.StartAsync();
        await using var relay = await HookRelay.StartAsync();
        relay.Target = target.Url;
        relay.LoseNextAnswer();
        using var client = new HttpClient();
        const string body = """{ "note": "<tag> café" }""";
        byte[] bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(body)];
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(relay.Url, Path))
        {
            Content = new ByteArrayContent(bytes),
            Headers = { { "X-Test", "one" }, { "X-MS-Dynamics-Msg-Size-Exceeded", "true" } },
        };
        request.Content.Headers.ContentType = new("application/json");

        using var answer = await client.SendAsync(request, RiftWorld.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        var received = Assert.Single(target.Requests);
        Assert.Equal(Path, received.Address);
        Assert.Equal(bytes, received.Body);
        Assert.Equal("application/json", received.Headers["Content-Type"]);
        Assert.Equal("one", received.Headers["X-Test"]);
        Assert.Equal("true", received.Headers["X-MS-Dynamics-Msg-Size-Exceeded"]);
        Assert.Equal(new HookRelay.Delivery(body, true, 204, true), Assert.Single(relay.Deliveries));
    }
}
