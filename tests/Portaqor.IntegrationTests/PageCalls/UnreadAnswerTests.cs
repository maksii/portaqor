using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>A page that asks for something large and reads nothing does not keep it in memory for as long as it likes.</summary>
public sealed class UnreadAnswerTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Empty;

    public sealed record Text(string Value);

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<Empty, Text>("long.text").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly()
            .Handle((_, _, _) => Task.FromResult(new Text(new string('x', 300_000))));
        p.Operation<Empty, OutgoingFile>("large.file").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly()
            .Handle((_, _, _) => Task.FromResult(new OutgoingFile("large.bin", "application/octet-stream", new MemoryStream(new byte[8 << 20]))));
    }

    [Theory]
    [InlineData("long.text")]
    [InlineData("large.file")]
    public async Task An_answer_that_is_not_read_is_broken_off(string operation)
    {
        var contact = Guid.CreateVersion7();
        await using var product = await Product.StartAsync(postgres, Register, new ProductOptions
        {
            Prepare = site => site.Dataverse.Add("contact", contact, new { fullname = "Ada" }),
            Settings = new Dictionary<string, string?> { ["Portaqor:Live:SlowReader"] = "00:00:01" },
            // No send buffer of the kernel, which else takes much of an answer that nobody reads.
            Services = all => all.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = endpoint =>
            {
                var listening = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                listening.SendBufferSize = 0;
                return listening;
            }),
        });
        using var client = product.Client(contact);
        var head = $"POST /v1/{product.Site.Name}/operations/{operation} HTTP/1.1\r\nHost: {product.Url.Authority}\r\nContent-Type: application/json\r\nContent-Length: 2\r\n"
            + string.Concat(client.DefaultRequestHeaders.Select(header => $"{header.Key}: {string.Join(' ', header.Value)}\r\n")) + "\r\n{}";
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await socket.ConnectAsync("127.0.0.1", product.Url.Port, Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes(head), Token);

        await Eventually.TrueAsync(() => product.Logs.ToString()!.Contains("did not read", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the end of the answer");
    }
}
