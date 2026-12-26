using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Pipeline;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>What catch-ups hold in memory: bounded in size, together for one caller, and not for longer than a page takes to read.</summary>
public sealed class CatchUpSizeTests(PostgresFixture postgres)
{
    private const string Key = "k1";
    private static readonly object[] Scopes = [new { name = "topic", key = Key }];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_page_that_missed_more_than_fits_is_told_to_read_again()
    {
        await using var world = await StartAsync("00:00:10");
        var contact = Guid.CreateVersion7();
        var position = await PositionAsync(world, contact);
        await SendAsync(world, contact, 100);
        var fits = await AskAsync(world, contact, position, atLeast: 100);
        Assert.Equal((100, null), (fits.GetProperty("events").GetArrayLength(), fits.GetProperty("reset").GetString()));

        await SendAsync(world, contact, 100);

        await Eventually.PassesAsync(async () =>
        {
            var (_, answer) = await world.AskAsync(contact, Scopes, after: position);
            Assert.Equal((0, "position"), (answer.GetProperty("events").GetArrayLength(), answer.GetProperty("reset").GetString()));
        });
        await using var stream = await world.OpenAsync(contact, Scopes, after: position);
        await Eventually.TrueAsync(() => stream.Events.Any(received => received.Event == "reset"), what: "the reset");
        Assert.Contains("position", stream.Events.Single(received => received.Event == "reset").Data, StringComparison.Ordinal);
        Assert.DoesNotContain(stream.Events, received => received.Event == "message");
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task Unread_catch_ups_of_one_caller_hold_no_more_than_a_bound(string accept)
    {
        await using var world = await StartAsync("00:00:30");
        var (contact, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var position = await PositionAsync(world, contact);
        await SendAsync(world, contact, 125);
        await AskAsync(world, contact, position, atLeast: 125);

        var unread = new List<Socket>();
        try
        {
            // Ten streams of 1 MB, and one caller may hold eight.
            for (var i = 0; i < 14; i++) unread.Add(await AskAndNeverReadAsync(world, contact, position, accept));

            // Only when the room is full, else a question of this test takes the place of one of the unread answers.
            await Eventually.TrueAsync(() => Held(world) > 7_400_000, what: "a full room of one caller");
            Assert.Equal("position", (await world.AskAsync(contact, Scopes, after: position)).Body.GetProperty("reset").GetString());
            // Somebody else is not affected.
            Assert.Equal(125, (await world.AskAsync(other, Scopes, after: position)).Body.GetProperty("events").GetArrayLength());
        }
        finally
        {
            foreach (var socket in unread) socket.Dispose();
        }

        // What was held is free again when the pages are gone.
        await Eventually.PassesAsync(async () => Assert.Equal(125, (await world.AskAsync(contact, Scopes, after: position)).Body.GetProperty("events").GetArrayLength()));
    }

    [Fact]
    public async Task Unread_catch_ups_of_all_callers_hold_no_more_than_a_bound()
    {
        // As on an instance with little memory.
        await using var world = await StartAsync("00:00:30", new AnswerRoom(8 << 20));
        var first = Guid.CreateVersion7();
        var position = await PositionAsync(world, first);
        await SendAsync(world, first, 100);
        await AskAsync(world, first, position, atLeast: 100);

        var unread = new List<Socket>();
        try
        {
            // Ten callers, each with more than its own bound lets it hold.
            for (var caller = 0; caller < 10; caller++)
            {
                var contact = caller == 0 ? first : Guid.CreateVersion7();
                for (var i = 0; i < 6; i++) unread.Add(await AskAndNeverReadAsync(world, contact, position, "application/json"));
            }

            await Eventually.TrueAsync(() => Held(world) > 7_600_000, what: "a full room of all");
            Assert.Equal("position", (await world.AskAsync(Guid.CreateVersion7(), Scopes, after: position)).Body.GetProperty("reset").GetString());
        }
        finally
        {
            foreach (var socket in unread) socket.Dispose();
        }
    }

    /// <summary>A page on a slow line gets its catch-up, though that takes longer than one write of a stream may wait.</summary>
    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task A_page_that_reads_steadily_gets_all_that_it_missed(string accept)
    {
        await using var world = await StartAsync("00:00:03");
        var contact = Guid.CreateVersion7();
        var position = await PositionAsync(world, contact);
        await SendAsync(world, contact, 100);
        await AskAsync(world, contact, position, atLeast: 100);

        using var page = await AskAndNeverReadAsync(world, contact, position, accept);
        var (buffer, received, watch) = (new byte[10_000], 0L, Stopwatch.StartNew());
        // 100 KB a second, three times the speed that an answer must at least be taken with.
        while (received < 800_000)
        {
            var length = await page.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, Token);
            Assert.True(length > 0, $"Closed after {received} bytes and {watch.Elapsed.TotalSeconds:F1} s.");
            received += length;
            var due = TimeSpan.FromSeconds(received / 100_000.0) - watch.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due, Token);
        }

        Assert.DoesNotContain("did not read", world.First.Logs.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_that_is_not_read_is_broken_off()
    {
        await using var world = await StartAsync("00:00:01");
        var contact = Guid.CreateVersion7();
        var position = await PositionAsync(world, contact);
        await SendAsync(world, contact, 20);
        await AskAsync(world, contact, position, atLeast: 20);

        using var socket = await AskAndNeverReadAsync(world, contact, position, "application/json");

        await Eventually.TrueAsync(() => world.First.Logs.ToString()!.Contains("did not read", StringComparison.Ordinal), TimeSpan.FromSeconds(40), "the end of the answer");
    }

    private static long Held(EchoWorld world) => world.First.Services.GetRequiredService<AnswerRoom>().Held;

    /// <summary>The server has no send buffer of its own, so that an answer that nobody reads stays in the service, whatever the kernel would take.</summary>
    private Task<EchoWorld> StartAsync(string slowReader, AnswerRoom? room = null) => EchoWorld.StartAsync(
        postgres, new() { ["Portaqor:Live:SlowReader"] = slowReader }, oneSite: true,
        services: all =>
        {
            if (room is not null) all.AddSingleton(room);
            all.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = endpoint =>
            {
                var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                socket.SendBufferSize = 0;
                return socket;
            });
        });

    private static async Task<string> PositionAsync(EchoWorld world, Guid contact) =>
        (await world.AskAsync(contact, Scopes)).Body.GetProperty("position").GetString()!;

    /// <summary>Events of 8 KB.</summary>
    private static async Task SendAsync(EchoWorld world, Guid contact, int count)
    {
        var (call, text) = (world.Call(contact), new string('x', 8_000));
        var work = world.First.Services.GetRequiredService<WorkUnits>().Begin();
        await call.InUnitOfWorkAsync(work, async () =>
        {
            for (var i = 0; i < count; i++) await call.Live.SendAsync("topic", Key, new Comment(text, i), Token);
            return 0;
        });
        await work.CommitAsync(Token);
    }

    /// <summary>An event is in an answer only when the reader of the instance has passed it.</summary>
    private static async Task<JsonElement> AskAsync(EchoWorld world, Guid contact, string after, int atLeast)
    {
        JsonElement body = default;
        await Eventually.PassesAsync(async () =>
        {
            var (status, answer) = await world.AskAsync(contact, Scopes, after: after);
            Assert.True(status == 200, answer.GetRawText() + world.First.Logs);
            body = answer;
            Assert.True(body.GetProperty("events").GetArrayLength() >= atLeast, body.GetRawText()[..Math.Min(200, body.GetRawText().Length)]);
        });
        return body;
    }

    private static async Task<Socket> AskAndNeverReadAsync(EchoWorld world, Guid contact, string after, string accept)
    {
        using var client = world.Client(contact);
        var url = world.First.Url;
        var body = JsonSerializer.Serialize(new { jobs = Array.Empty<Guid>(), scopes = Scopes, after });
        var head = $"POST /v1/customers/events HTTP/1.1\r\nHost: {url.Authority}\r\nAccept: {accept}\r\nContent-Type: application/json\r\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
            + string.Concat(client.DefaultRequestHeaders.Select(header => $"{header.Key}: {string.Join(' ', header.Value)}\r\n")) + "\r\n" + body;
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await socket.ConnectAsync("127.0.0.1", url.Port, Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes(head), Token);
        return socket;
    }
}
