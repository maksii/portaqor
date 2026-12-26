using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Files;

/// <summary>A download holds a block of its file while the page takes it, so it counts for the room like every answer that waits.</summary>
public sealed class UnreadDownloadTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Downloads_that_nobody_reads_hold_no_more_than_the_share_of_their_caller()
    {
        await using var world = await NoteWorld.StartAsync(
            postgres, services: all => all.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = endpoint =>
            {
                var listening = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                listening.SendBufferSize = 0;
                return listening;
            }));
        var uploaded = await world.UploadAsync(world.Ada, "large.pdf", TestContent.Pdf(2_900_000));
        Assert.True(uploaded.Status == 200, uploaded.Text);
        var file = (await world.RunAsync("list", world.Ada, new { recordId = world.Case })).Json.GetProperty("items")[0].GetProperty("id").GetGuid();
        var input = new { recordId = world.Case, fileId = file };

        var sockets = new List<Socket>();
        try
        {
            // Four blocks of two MB are the share of one caller.
            for (var i = 0; i < 4; i++)
            {
                using var request = world.Request(world.Product.Url, world.Ada, "operations/case.files.download", NoteWorld.Json(input));
                var body = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
                var head = $"POST {request.RequestUri!.AbsolutePath} HTTP/1.1\r\nHost: {request.RequestUri.Authority}\r\nContent-Type: application/json\r\n"
                    + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
                    + string.Concat(request.Headers.Select(header => $"{header.Key}: {string.Join(' ', header.Value)}\r\n")) + "\r\n" + body;
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
                sockets.Add(socket);
                await socket.ConnectAsync("127.0.0.1", request.RequestUri.Port, TestContext.Current.CancellationToken);
                await socket.SendAsync(Encoding.UTF8.GetBytes(head), TestContext.Current.CancellationToken);
                // The answer has begun.
                Assert.True(await socket.ReceiveAsync(new byte[1], TestContext.Current.CancellationToken) == 1);
            }

            using var refused = await world.SendAsync("download", world.Ada, NoteWorld.Json(input));

            Assert.Equal((HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(5)), (refused.StatusCode, refused.Headers.RetryAfter?.Delta));
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }

        // Its own room is free again.
        await Eventually.TrueAsync(async () =>
        {
            using var again = await world.SendAsync("download", world.Ada, NoteWorld.Json(input));
            return again.StatusCode == HttpStatusCode.OK;
        }, what: "a download");
    }
}
