using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class HttpTests
{
    private static HttpClient Client() => new(new SocketsHttpHandler { AllowAutoRedirect = false });

    [Fact]
    public async Task A_receiver_follows_its_script()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var client = Client();
        receiver.Script.Next(Reply.Busy(429, 3), Reply.Redirect("http://10.0.0.1/"), Reply.Normal(), Reply.Status(400, "no", "text/plain", ("x-reason", "test")));
        async Task<HttpResponseMessage> PostAsync() => await client.PostAsync(new Uri(receiver.Url, "/hook?a=1"), new StringContent("body"));

        Assert.Equal(3, (await PostAsync()).Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        Assert.Equal("http://10.0.0.1/", (await PostAsync()).Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync()).StatusCode);
        Assert.Equal("test", (await PostAsync()).Headers.GetValues("x-reason").Single());
        var received = await receiver.WaitForAsync(4);
        Assert.All(received, r => Assert.Equal(("POST", "/hook?a=1", "body"), (r.Method, r.Address, r.Text)));
        Assert.Equal([429, 302, 204, 400], received.Select(r => r.Status));
    }

    [Fact]
    public async Task Bodies_can_be_slow_or_cut()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        using var client = Client();
        receiver.Script.Next(Reply.SlowBody(3, 100, TimeSpan.FromMilliseconds(100)), Reply.CutBody(1000, 10), Reply.Drop());
        var watch = Stopwatch.StartNew();
        Assert.Equal(300, (await client.GetByteArrayAsync(receiver.Url)).Length);
        Assert.True(watch.ElapsedMilliseconds >= 280);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetByteArrayAsync(receiver.Url));
        client.DefaultRequestHeaders.ConnectionClose = true;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetByteArrayAsync(receiver.Url));

        receiver.Script.Always(Reply.After(TimeSpan.FromSeconds(30)));
        using var limit = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(receiver.Url, limit.Token));
        await Eventually.TrueAsync(() => receiver.Requests[^1].Aborted);
    }

    [Fact]
    public async Task A_service_can_process_private_requests_without_keeping_them()
    {
        await using var service = await FakeService.StartAsync();
        service.Capture = new() { Include = request => request.Method == "GET", Limit = 1 };
        using var client = Client();
        using var first = await client.GetAsync(new Uri(service.Url, "first"));
        using var second = await client.GetAsync(new Uri(service.Url, "second"));
        using var response = await client.PostAsync(service.Url, new StringContent("private"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, service.Effects);
        Assert.Equal("/second", Assert.Single(service.Requests).Address);
        service.ClearRequests();
        Assert.Empty(service.Requests);
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Capture = new() { Limit = -1 });
    }

    [Fact]
    public async Task A_service_checks_credentials()
    {
        await using var service = await FakeService.StartAsync();
        using var client = Client();
        service.ApiKey = ("x-api-key", "invented");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(service.Url)).StatusCode);
        client.DefaultRequestHeaders.Add("x-api-key", "invented");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(service.Url)).StatusCode);

        service.Client = ("client", "invented-secret");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(service.Url)).StatusCode);
        async Task<HttpResponseMessage> TokenAsync(string secret) => await client.PostAsync(service.TokenUrl,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = "client", ["client_secret"] = secret }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await TokenAsync("wrong")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", (string?)(await (await TokenAsync("invented-secret")).Content.ReadFromJsonAsync<JsonObject>())!["access_token"]);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(service.Url)).StatusCode);
        service.RevokeTokens();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(service.Url)).StatusCode);
        Assert.Equal((1, 5), (service.TokensIssued, service.Requests.Count));
    }

    [Fact]
    public async Task A_service_does_a_repeated_request_once()
    {
        await using var service = await FakeService.StartAsync();
        var number = 0;
        service.On("POST", "/orders", _ => new JsonObject { ["number"] = ++number });
        using var client = Client();
        async Task<int> OrderAsync(string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(service.Url, "/orders")) { Headers = { { "Idempotency-Key", key } } };
            using var response = await client.SendAsync(request);
            return (int)(await response.Content.ReadFromJsonAsync<JsonObject>())!["number"]!;
        }
        Assert.Equal((1, 1, 2), (await OrderAsync("a"), await OrderAsync("a"), await OrderAsync("b")));
        Assert.Equal((2, 3), (service.Effects, service.Requests.Count));
    }
}
