using Portaqor.Hosting;

namespace Portaqor.Tests;

/// <summary>The same decisions as a browser takes, so that <c>check</c> neither hides a blocked call nor complains about a good site.</summary>
public sealed class ConnectPolicyTests
{
    private static readonly Uri Page = new("https://portal.example.com");

    [Theory]
    [InlineData("connect-src 'self' https://api.example.com")]
    [InlineData("script-src 'self'; frame-ancestors 'none'")]
    [InlineData("default-src 'none'; connect-src https://api.example.com;")]
    [InlineData("default-src 'self' https://api.example.com")]
    [InlineData("CONNECT-SRC HTTPS://API.EXAMPLE.COM")]
    [InlineData("connect-src api.example.com")]
    [InlineData("connect-src http://api.example.com")]
    [InlineData("connect-src https://api.example.com:443")]
    [InlineData("connect-src http://api.example.com:80")]
    [InlineData("connect-src https://api.example.com:*")]
    [InlineData("connect-src https://*.example.com")]
    [InlineData("connect-src *.example.com")]
    [InlineData("connect-src https:")]
    [InlineData("connect-src *")]
    [InlineData("connect-src https://api.example.com/")]
    [InlineData("connect-src https://api.example.com/v1/")]
    [InlineData("connect-src https://api.example.com/v%31/customers/")]
    [InlineData("connect-src\thttps://api.example.com ; connect-src 'none'")]
    [InlineData("connect-src https://api.example.com, default-src https:")]
    [InlineData("connect-src 'none' https://api.example.com")]
    public void An_address_that_the_policy_names_is_allowed(string policy) =>
        Assert.Null(ConnectPolicy.BlockedBy(policy, Page, new Uri("https://api.example.com/v1/customers/events")));

    [Theory]
    [InlineData("connect-src 'self'", "connect-src")]
    [InlineData("connect-src", "connect-src")]
    [InlineData("connect-src 'none'", "connect-src")]
    [InlineData("connect-src 'none'; default-src *", "connect-src")]
    [InlineData("default-src 'self'; script-src https://api.example.com", "default-src")]
    [InlineData("connect-src https://api.example.org", "connect-src")]
    [InlineData("connect-src https://example.com", "connect-src")]
    [InlineData("connect-src https://*.api.example.com", "connect-src")]
    [InlineData("connect-src https://evilapi.example.com", "connect-src")]
    [InlineData("connect-src https://api.example.com:8443", "connect-src")]
    [InlineData("connect-src https://api.example.com/v1", "connect-src")]
    [InlineData("connect-src https://api.example.com/v2/", "connect-src")]
    [InlineData("connect-src https://api.example.com/v1%2Fcustomers/", "connect-src")]
    [InlineData("connect-src https://api.example.com/v1%2F", "connect-src")]
    [InlineData("connect-src wss://api.example.com", "connect-src")]
    [InlineData("connect-src wss:", "connect-src")]
    [InlineData("connect-src 'nonce-abc' 'unsafe-inline'", "connect-src")]
    [InlineData("connect-src https://api.example.com, default-src 'self'", "default-src")]
    public void Any_other_address_is_blocked_by_the_directive_that_decides(string policy, string directive) =>
        Assert.Equal(directive, ConnectPolicy.BlockedBy(policy, Page, new Uri("https://api.example.com/v1/customers/events")));

    [Fact]
    public void Self_is_the_origin_of_the_page_and_a_port_must_be_named()
    {
        Assert.Null(ConnectPolicy.BlockedBy("connect-src 'self'", Page, new Uri("https://portal.example.com/v1/customers/events")));
        Assert.Equal("connect-src", ConnectPolicy.BlockedBy("connect-src 'self'", Page, new Uri("https://portal.example.com:8443/v1/customers/events")));
        Assert.Equal("connect-src", ConnectPolicy.BlockedBy("connect-src https://api.example.com", Page, new Uri("https://api.example.com:8443/v1/customers/events")));
        Assert.Null(ConnectPolicy.BlockedBy("connect-src https://api.example.com:8443", Page, new Uri("https://api.example.com:8443/v1/customers/events")));
        Assert.Null(ConnectPolicy.BlockedBy("connect-src http://localhost:5000", Page, new Uri("http://localhost:5000/v1/customers/events")));
        Assert.Equal("connect-src", ConnectPolicy.BlockedBy("connect-src https:", Page, new Uri("http://localhost:5000/v1/customers/events")));
        Assert.Null(ConnectPolicy.BlockedBy("connect-src http://[::1]:5000", Page, new Uri("http://[::1]:5000/v1/customers/events")));
    }
}
