using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>A whole instance with a bound of 14 connections, set as a host sets it.</summary>
public sealed class FullInstanceTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_full_instance_says_when_to_come_again_answers_its_health_checks_and_warns_of_too_many_streams()
    {
        var options = new ProductOptions
        {
            Services = services => services.Configure<KestrelServerOptions>(kestrel => kestrel.Limits.MaxConcurrentConnections = 14),
        };
        await using var product = await Product.StartAsync(postgres, _ => { }, options);

        await Echo.EchoWorld.IsReadingAsync(product);
        // 7 are served, of which 5 leave room for calls, and the usual limit is 5,000.
        Assert.Contains(product.Services.GetRequiredService<Notices>().Current, notice =>
            notice.Text.Contains("StreamsPerInstance is 5000", StringComparison.Ordinal) && notice.Text.Contains("that is 5 streams", StringComparison.Ordinal));

        var held = new List<TcpClient>();
        try
        {
            // Served connections that stay open, each after one answer.
            for (var i = 0; i < 7; i++) held.Add(await OpenAsync(product.Url, "GET /health/live HTTP/1.1\r\nHost: localhost\r\n\r\n"));

            using var call = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = product.Url };
            using var refused = await call.PostAsync("/v1/customers/operations/ping", new StringContent("{}"), Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), refused.Headers.RetryAfter?.Delta);
            Assert.True(refused.Headers.ConnectionClose);

            using var ready = await call.GetAsync("/health/ready", Token);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }
        finally
        {
            foreach (var client in held) client.Dispose();
        }
    }

    private static async Task<TcpClient> OpenAsync(Uri url, string request)
    {
        var client = new TcpClient();
        await client.ConnectAsync(url.Host, url.Port, Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), Token);
        var buffer = new byte[1024];
        var read = await stream.ReadAsync(buffer, Token);
        // By the application, which keeps the connection.
        Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        Assert.DoesNotContain("Connection: close", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        return client;
    }
}
