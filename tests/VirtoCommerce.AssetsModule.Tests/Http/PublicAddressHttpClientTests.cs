using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VirtoCommerce.AssetsModule.Web;
using VirtoCommerce.AssetsModule.Web.Http;
using Xunit;

namespace VirtoCommerce.AssetsModule.Tests.Http;

/// <summary>
/// Upload by url saves the downloaded response as a readable blob, so the download must not reach internal addresses.
/// </summary>
[Trait("Category", "Unit")]
public class PublicAddressHttpClientTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.20.30")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::7f00:1")]
    [InlineData("::ffff:0:7f00:1")]
    [InlineData("64:ff9b::a00:5")]
    [InlineData("2002:7f00:1::")]
    [InlineData("2001:0:7f00:1::")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.5")]
    // The Azure WireServer in every form that carries an IPv4 address, not covered by the platform check yet
    [InlineData("::ffff:168.63.129.16")]
    [InlineData("64:ff9b::a83f:8110")]
    [InlineData("2002:a83f:8110::")]
    // SIIT, not covered by the platform check yet
    [InlineData("::ffff:0:a00:5")]
    // Documentation and other non-routable ranges, from the platform check
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("2001:db8::1")]
    public void IsPublicAddress_LoopbackPrivateLinkLocalTranslatedOrReserved_ReturnsFalse(string address)
    {
        PublicAddressHttpClient.IsPublicAddress(IPAddress.Parse(address)).Should().BeFalse();
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("20.60.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2606:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    // NAT64 and 6to4 carrying a public IPv4 address: the platform check unwraps them
    [InlineData("64:ff9b::808:808")]
    [InlineData("2002:808:808::")]
    public void IsPublicAddress_PublicAddress_ReturnsTrue(string address)
    {
        PublicAddressHttpClient.IsPublicAddress(IPAddress.Parse(address)).Should().BeTrue();
    }

    // Through the module's own registration, since an unregistered name gives the default, unchecked client.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task ModuleRegisteredClient_LoopbackHost_RefusesToConnect(string host)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var services = new ServiceCollection();
        new Module { Configuration = new ConfigurationBuilder().Build() }.Initialize(services);
        await using var serviceProvider = services.BuildServiceProvider();
        var client = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(PublicAddressHttpClient.Name);
        client.Timeout = TimeSpan.FromSeconds(10);

        var act = () => client.GetAsync(new Uri($"http://{host}:{port}/internal.png"));

        // No status code and the reason in the message: AssetsController returns exactly that as a 400.
        var refusal = await act.Should().ThrowAsync<HttpRequestException>();
        refusal.Which.StatusCode.Should().BeNull();
        refusal.Which.Message.Should().Contain("is not a public address");
        refusal.WithInnerException<IOException>().WithMessage($"Host '{host}' is not a public address*");
        listener.Pending().Should().BeFalse();
    }

    // An IPv6 literal is refused the same way. No listener: the refusal comes before any connection, and the message
    // tells it apart from a connection that failed.
    [Theory]
    [InlineData("http://[::1]:8080/internal.png")]
    [InlineData("http://[::ffff:127.0.0.1]:8080/internal.png")]
    [InlineData("http://[fd00:ec2::254]/latest/meta-data/")]
    public async Task ModuleRegisteredClient_InternalIPv6Literal_RefusesToConnect(string url)
    {
        var services = new ServiceCollection();
        new Module { Configuration = new ConfigurationBuilder().Build() }.Initialize(services);
        await using var serviceProvider = services.BuildServiceProvider();
        var client = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(PublicAddressHttpClient.Name);
        client.Timeout = TimeSpan.FromSeconds(10);

        var act = () => client.GetAsync(new Uri(url));

        var refusal = await act.Should().ThrowAsync<HttpRequestException>();
        refusal.Which.StatusCode.Should().BeNull();
        refusal.Which.Message.Should().Contain("is not a public address");
    }
}
