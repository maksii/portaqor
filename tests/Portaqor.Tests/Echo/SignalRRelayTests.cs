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
}
