using Portaqor.Rift;

namespace Portaqor.Tests.Rift;

public sealed class ServiceTargetTests
{
    private static readonly Uri Registered = new("https://erp.example.com/api/v2/");
    private readonly ServiceTarget _target = new("erp", Registered);

    [Theory]
    [InlineData("orders")]
    [InlineData("orders/5?filter=a%20b&next=https%3A%2F%2Fother")]
    [InlineData("orders/a%20b")]
    [InlineData("orders/J%C3%BCrgen")]
    [InlineData("")]
    [InlineData("https://erp.example.com/api/v2/orders")]
    [InlineData("HTTPS://ERP.example.com:443/api/v2/orders")]
    public void Addresses_below_the_registered_one_are_allowed(string relative) => _target.Check(Request(relative));

    [Theory]
    [InlineData("https://evil.example.com/api/v2/orders")]
    [InlineData("//evil.example.com/api/v2/orders")]
    [InlineData("http://erp.example.com/api/v2/orders")]
    [InlineData("https://erp.example.com:8443/api/v2/orders")]
    [InlineData("https://erp.example.com.evil.example.com/api/v2/orders")]
    [InlineData("https://user:secret@erp.example.com/api/v2/orders")]
    [InlineData("/other")]
    [InlineData("/api/v20/orders")]
    [InlineData("../admin")]
    [InlineData("%2e%2e/admin")]
    [InlineData("%2e%2e%2fadmin")]
    [InlineData("%252e%252e%252fadmin")]
    [InlineData("a%2f%2fb")]
    [InlineData("a//b")]
    [InlineData("a%5c..%5cb")]
    [InlineData("a%255cb")]
    [InlineData("a%25252fb")]
    [InlineData("orders#part")]
    public void Addresses_that_leave_it_are_refused_without_telling_the_input(string relative)
    {
        var error = Assert.Throws<PortaqorException>(() => _target.Check(Request(relative)));

        Assert.Equal(ErrorCode.Failed, error.Code);
        Assert.DoesNotContain("evil", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("admin", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_host_header_is_refused()
    {
        var request = Request("orders");
        request.Headers.Host = "evil.example.com";

        Assert.Throws<PortaqorException>(() => _target.Check(request));
        Assert.Throws<PortaqorException>(() => _target.Check(new HttpRequestMessage(HttpMethod.Get, new Uri("orders", UriKind.Relative))));
    }

    /// <summary>As <see cref="HttpClient"/> combines the two.</summary>
    private static HttpRequestMessage Request(string relative) => new(HttpMethod.Get, new Uri(Registered, relative));
}
