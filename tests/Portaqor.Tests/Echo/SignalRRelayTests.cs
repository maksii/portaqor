using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Echo;

namespace Portaqor.Tests.Echo;

public sealed class SignalRRelayTests
{
    [Theory]
    [InlineData("http://example.net")]
    [InlineData("https://example.net/path")]
    [InlineData("https://example.net/?option=test")]
    [InlineData("relative")]
    public void Configuration_requires_a_fixed_HTTPS_service_origin(string value)
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddPortaqorSignalR(new Uri(value, UriKind.RelativeOrAbsolute)));
    }

    [Theory]
    [InlineData("https://example.net/client/?hub=eventshub&asrs.op=%2Fv1%2Fsignalr&asrs_request_id=123", true)]
    [InlineData("https://example.net/client/?hub=eventshub&id=unknown", false)]
    [InlineData("https://example.net/client/?hub=eventshub&access_token=invalid", false)]
    [InlineData("https://unlisted.example/client/?hub=eventshub", false)]
    [InlineData("http://example.net/client/?hub=eventshub", false)]
    [InlineData("https://example.net:8080/client/?hub=eventshub", false)]
    [InlineData("https://example.net/elsewhere/?hub=eventshub", false)]
    public void Only_the_configured_service_and_ordinary_SDK_routing_parameters_are_accepted(string value, bool allowed)
    {
        using var relay = new SignalRRelay(new Uri("https://example.net"));
        Assert.Equal(allowed, relay.TryDestination(value, out var destination));
        if (allowed) Assert.Equal(new Uri(value.Replace("https:", "wss:", StringComparison.Ordinal)), destination);
    }

    [Fact]
    public async Task The_relay_requires_an_upgrade_before_asking_the_service()
    {
        using var relay = new SignalRRelay(new Uri("https://example.net"));
        var http = new DefaultHttpContext();
        await relay.ConnectAsync(http, _ => throw new InvalidOperationException());
        Assert.Equal(StatusCodes.Status400BadRequest, http.Response.StatusCode);
    }

    [Theory]
    [InlineData(503, "")]
    [InlineData(200, "invalid")]
    [InlineData(200, "{}")]
    [InlineData(200, """{"url":"https://unlisted.example/client/"}""")]
    [InlineData(200, """{"url":"https://example.net/client/"}""")]
    [InlineData(200, """{"url":"https://example.net/client/","accessToken":""}""")]
    public async Task Negotiation_is_isolated_and_an_unusable_service_response_stays_private(int status, string reply)
    {
        using var relay = new SignalRRelay(new Uri("https://example.net"));
        var http = new DefaultHttpContext();
        http.Features.Set<IHttpWebSocketFeature>(new PendingUpgrade());
        http.Request.Host = new HostString("api.example.net");
        http.Request.Headers.Cookie = "synthetic=example";
        http.Request.Headers.Origin = "https://portal.example.net";
        http.Request.Headers.Authorization = "Bearer example";
        using var body = new MemoryStream();
        http.Response.Body = body;
        await relay.ConnectAsync(http, async local =>
        {
            Assert.Equal(HttpMethods.Post, local.Request.Method);
            Assert.Equal("/v1/signalr/negotiate", local.Request.Path.Value);
            Assert.Equal("localhost", local.Request.Host.Host);
            Assert.False(local.Request.QueryString.HasValue);
            Assert.False(local.Request.Headers.ContainsKey("Authorization"));
            Assert.False(local.Request.Headers.ContainsKey("Cookie"));
            Assert.False(local.Request.Headers.ContainsKey("Origin"));
            local.Response.StatusCode = status;
            await local.Response.WriteAsync(reply, local.RequestAborted);
        });

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, http.Response.StatusCode);
        Assert.Equal(0, body.Length);
    }

    private sealed class PendingUpgrade : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new InvalidOperationException();
    }
}
