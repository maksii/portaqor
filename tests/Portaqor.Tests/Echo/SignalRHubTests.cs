using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Portaqor.Pipeline;

namespace Portaqor.Tests.Echo;

/// <summary>An in-process SignalR connection with a recording page edge. No database or portal.</summary>
public sealed class SignalRHubTests
{
    private const string Origin = "https://portal.example.com";
    private const string Body = """{"scopes":[{"name":"case","key":"blue"}]}""";
    private static readonly string Message = string.Concat(new string('a', 8191), "🍵", new string('b', 70_000));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static WebApplication Host()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration.AddInMemoryCollection(TestModel.Short());
        builder.AddPortaqor(p => p.DataverseToken((_, _) => throw new InvalidOperationException()));
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddSingleton<IPageEdge, RecordingEdge>();
        builder.Services.AddPortaqorSignalR();
        var app = builder.Build();
        app.MapPortaqor();
        return app;
    }

    [Fact]
    public async Task The_optional_hub_accepts_neither_public_negotiation_nor_unlisted_browser_origins()
    {
        await using var app = Host();
        await app.StartAsync(Token);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Origin", "https://other.example.com");
        using var negotiation = await client.PostAsync("/v1/signalr/negotiate", null, Token);
        using var query = await client.GetAsync("/v1/signalr?extra=1", Token);
        using var origin = await client.GetAsync("/v1/signalr", Token);
        Assert.Equal(HttpStatusCode.BadRequest, negotiation.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, origin.StatusCode);
        Assert.True(origin.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Follow_uses_the_page_headers_and_preserves_chunks_and_retry_delays(bool visitor)
    {
        await using var app = Host();
        await app.StartAsync(Token);
        var client = app.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Origin = Origin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = await client.ConnectAsync(new Uri("ws://localhost/v1/signalr"), timeout.Token);
        await SendAsync(socket, new { protocol = "json", version = 1 }, timeout.Token);
        await using var frames = ReceiveAsync(socket, timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal("{}", frames.Current);

        var input = new
        {
            site = "customers", client = "browser", body = Body, information = "{}",
            authorization = visitor ? null : "Bearer test", jobKey = visitor ? "test" : null,
        };
        await SendAsync(socket, new { type = 4, invocationId = "1", target = "Follow", arguments = new[] { input } }, timeout.Token);
        var data = new StringBuilder();
        while (true)
        {
            Assert.True(await frames.MoveNextAsync());
            using var frame = JsonDocument.Parse(frames.Current);
            var result = frame.RootElement;
            var type = result.GetProperty("type").GetInt32();
            if (type == 3)
            {
                Assert.False(result.TryGetProperty("error", out _));
                break;
            }

            Assert.Equal(2, type);
            var item = result.GetProperty("item");
            Assert.Equal(visitor ? 429 : 200, item.GetProperty("status").GetInt32());
            if (visitor) Assert.Equal("15", item.GetProperty("retryAfter").GetString());
            data.Append(item.GetProperty("data").GetString());
        }

        Assert.Equal(visitor ? "busy" : Message, data.ToString());
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
    }

    private static Task SendAsync(WebSocket socket, object value, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value) + '\u001e'), WebSocketMessageType.Text, true, token);

    private static async IAsyncEnumerable<string> ReceiveAsync(WebSocket socket, [EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new byte[4096];
        using var pending = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            var frame = await socket.ReceiveAsync(buffer, token);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            for (var i = 0; i < frame.Count; i++)
            {
                if (buffer[i] == 30)
                {
                    yield return Encoding.UTF8.GetString(pending.ToArray());
                    pending.SetLength(0);
                }
                else pending.WriteByte(buffer[i]);
            }
        }
    }

    private sealed class RecordingEdge : IPageEdge
    {
        public async Task RunAsync(HttpContext http, PageRoute route, Func<PageCaller, CancellationToken, Task> next)
        {
            var request = http.Request;
            Assert.Equal("events", route.Name);
            Assert.Equal(HttpMethods.Post, request.Method);
            Assert.Equal("customers", request.RouteValues["site"]);
            Assert.Equal(Origin, request.Headers.Origin.ToString());
            Assert.Equal("browser", request.Headers[PageHeaders.Client].ToString());
            Assert.Equal("{}", request.Headers[PageHeaders.Information].ToString());
            using var reader = new StreamReader(request.Body);
            Assert.Equal(Body, await reader.ReadToEndAsync(http.RequestAborted));
            if (request.Headers.TryGetValue(PageHeaders.JobKey, out var key))
            {
                Assert.Equal("test", key.ToString());
                Assert.Equal(0, request.Headers.Authorization.Count);
                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                http.Response.Headers.RetryAfter = "15";
                await http.Response.WriteAsync("busy", http.RequestAborted);
            }
            else
            {
                Assert.Equal("Bearer test", request.Headers.Authorization.ToString());
                await http.Response.WriteAsync(Message, http.RequestAborted);
            }
        }
    }
}
