using System.Net;
using Portaqor.Rift;
using Portaqor.TestKit;

namespace Portaqor.Tests.Rift;

public sealed class AddressFilterTests
{
    private static readonly IPNetwork[] Everything = [IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("::/0")];

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.255.255")]
    [InlineData("2606:4700::1111")]
    [InlineData("64:ff9b::808:808")]
    public void Public_addresses_are_allowed(string address) => Assert.True(AddressFilter.IsAllowed(IPAddress.Parse(address), []));

    [Theory]
    // Addresses that tell the credentials of the host, and addresses of nobody
    [InlineData("169.254.169.254")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:a9fe:a9fe::1")]
    [InlineData("2001:4860::5efe:a9fe:a9fe")]
    [InlineData("168.63.129.16")]
    [InlineData("100.100.100.200")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("fe80::1%3")]
    [InlineData("ff02::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fd20:ce::254")]
    public void Some_addresses_are_refused_also_when_they_are_listed(string address)
    {
        Assert.False(AddressFilter.IsAllowed(IPAddress.Parse(address), []));
        Assert.False(AddressFilter.IsAllowed(IPAddress.Parse(address), Everything));
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:10.1.2.3")]
    [InlineData("::ffff:0:10.1.2.3")]
    [InlineData("::10.1.2.3")]
    [InlineData("64:ff9b::a01:203")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("2002:a01:203::1")]
    [InlineData("2001:4860::200:5efe:a01:203")]
    [InlineData("2001:db8::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("4000::1")]
    public void Private_addresses_are_refused_unless_they_are_listed(string address)
    {
        Assert.False(AddressFilter.IsAllowed(IPAddress.Parse(address), []));
        Assert.True(AddressFilter.IsAllowed(IPAddress.Parse(address), Everything));
    }

    [Fact]
    public void A_listed_network_allows_only_itself()
    {
        IPNetwork[] listed = [IPNetwork.Parse("10.20.0.0/16")];

        Assert.True(AddressFilter.IsAllowed(IPAddress.Parse("10.20.1.1"), listed));
        Assert.True(AddressFilter.IsAllowed(IPAddress.Parse("::ffff:10.20.1.1"), listed));
        Assert.False(AddressFilter.IsAllowed(IPAddress.Parse("10.21.1.1"), listed));
        Assert.True(AddressFilter.IsAllowed(IPAddress.Parse("8.8.8.8"), listed));
    }

    [Fact]
    public void Plain_http_needs_a_listed_network_also_for_a_public_address()
    {
        IPNetwork[] listed = [IPNetwork.Parse("10.20.0.0/16")];

        Assert.True(AddressFilter.IsAllowed(IPAddress.Parse("10.20.1.1"), listed, onlyListed: true));
        Assert.False(AddressFilter.IsAllowed(IPAddress.Parse("8.8.8.8"), listed, onlyListed: true));
    }
}
