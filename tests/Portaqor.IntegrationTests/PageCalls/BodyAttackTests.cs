using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Callers that announce a body and send next to nothing of it.</summary>
public sealed class BodyAttackTests(PostgresFixture postgres)
{
    private const int Megabyte = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Echoed(string Text);

    private static void Register(PortaqorBuilder p) =>
        p.Operation<Echoed, Echoed>("echo").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) => Task.FromResult(input));

    private Task<PageWorld> StartAsync(string duration = "00:00:30") => PageWorld.StartAsync(postgres, Register, new() { ["Portaqor:Limits:Duration"] = duration });

    [Fact]
    public async Task A_body_takes_no_memory_before_it_arrives_and_has_a_deadline()
    {
        await using var world = await StartAsync("00:00:05");
        var token = world.Site().Portal.Token(PageWorld.Ada);
        var clients = new List<Attack>();
        try
        {
            var before = GC.GetTotalMemory(forceFullCollection: true);
            for (var number = 0; number < 200; number++)
                clients.Add(await Attack.StartAsync(world, "operations/echo", Megabyte, "{", ("Authorization", $"Bearer {token}"), ("Portaqor-Request-Key", PageWorld.NewKey())));
            // Nothing tells from outside that all are being read, so this waits well within the deadline.
            await Task.Delay(TimeSpan.FromSeconds(1.5), Token);
            var held = GC.GetTotalMemory(forceFullCollection: true) - before;

            Assert.True(held < 100 * Megabyte, $"200 bodies of one byte hold {held / Megabyte} MB.");
            foreach (var client in clients) Assert.Contains(await client.StatusAsync(TimeSpan.FromSeconds(20)), (int[])[429, 503]);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    /// <summary>
    /// The web server stops at 30,000,000 bytes by itself. It reads an announced body that is larger away only when told so, and without that it
    /// closes while a proxy still sends, which then answers 502 in place of the refusal.
    /// </summary>
    [Theory]
    [InlineData("v1/customers/operations/echo", true, 413)]
    [InlineData("v1/customers/operations/echo", false, 401)]
    [InlineData("v1/hooks/nobody/nothing", false, 413)]
    public async Task A_body_that_is_refused_unread_is_read_away_however_large_it_is(string path, bool isSignedIn, int expected)
    {
        await using var world = await StartAsync();
        const int Length = 40 * Megabyte;
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync("127.0.0.1", world.First.Url.Port, Token);
        var head = $"POST /{path} HTTP/1.1\r\nHost: x\r\nOrigin: {world.Site().Portal.Url.GetLeftPart(UriPartial.Authority)}\r\nPortaqor-Client: 1.0.0\r\n"
            + (isSignedIn ? $"Authorization: Bearer {world.Site().Portal.Token(PageWorld.Ada)}\r\n" : "")
            + $"Content-Type: application/json\r\nContent-Length: {Length}\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(head), Token);
        var buffer = new byte[Megabyte];
        var count = await socket.ReceiveAsync(buffer, Token);
        Assert.StartsWith($"HTTP/1.1 {expected} ", Encoding.ASCII.GetString(buffer, 0, count), StringComparison.Ordinal);

        // A proxy goes on sending. All of it is taken, and the connection still serves.
        Array.Clear(buffer);
        for (var sent = 0; sent < Length;) sent += await socket.SendAsync(buffer.AsMemory(0, Math.Min(buffer.Length, Length - sent)), Token);
        await socket.SendAsync("GET /health/live HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray(), Token);
        var answers = new StringBuilder();
        while (!answers.ToString().Contains("HTTP/1.1 200", StringComparison.Ordinal))
        {
            count = await socket.ReceiveAsync(buffer, Token);
            Assert.NotEqual(0, count);
            answers.Append(Encoding.ASCII.GetString(buffer, 0, count));
        }
    }

    [Theory]
    // A visitor with an invented key: the job is looked up first, and nothing of the body is waited for.
    [InlineData("jobs/10000000-0000-4000-8000-000000000009/input", Megabyte, 403)]
    // Without a job in the address a visitor's body is small.
    [InlineData("events", 64 * 1024, 413)]
    [InlineData("jobs/10000000-0000-4000-8000-000000000009/cancel", 64 * 1024, 413)]
    public async Task A_visitor_gets_an_answer_before_the_body(string path, int length, int expected)
    {
        await using var world = await StartAsync();
        using var client = await Attack.StartAsync(world, path, length, "", ("Portaqor-Job-Key", PageWorld.NewKey()), ("Portaqor-Request-Key", PageWorld.NewKey()));

        Assert.Equal(expected, await client.StatusAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("events")]
    [InlineData("jobs/10000000-0000-4000-8000-000000000009/cancel")]
    [InlineData("jobs/10000000-0000-4000-8000-000000000009/input")]
    public async Task Every_body_read_has_a_deadline(string path)
    {
        await using var world = await StartAsync("00:00:01");
        using var client = await Attack.StartAsync(
            world, path, 1000, "{", ("Authorization", $"Bearer {world.Site().Portal.Token(PageWorld.Ada)}"), ("Portaqor-Request-Key", PageWorld.NewKey()));

        Assert.Equal(503, await client.StatusAsync(TimeSpan.FromSeconds(15)));
    }

    /// <summary>One request whose body never arrives completely.</summary>
    private sealed class Attack : IDisposable
    {
        private readonly TcpClient _client = new();

        public static async Task<Attack> StartAsync(PageWorld world, string path, int length, string begin, params (string Name, string Value)[] headers)
        {
            var attack = new Attack();
            await attack._client.ConnectAsync(world.First.Url.Host, world.First.Url.Port, Token);
            var origin = world.Site().Portal.Url.GetLeftPart(UriPartial.Authority);
            var lines = string.Concat(headers.Select(header => $"{header.Name}: {header.Value}\r\n"));
            await attack._client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST /v1/customers/{path} HTTP/1.1\r\nHost: x\r\nOrigin: {origin}\r\nPortaqor-Client: 1.0.0\r\nContent-Type: application/json\r\nContent-Length: {length}\r\n{lines}\r\n{begin}"), Token);
            return attack;
        }

        public async Task<int> StatusAsync(TimeSpan patience)
        {
            var buffer = new byte[4096];
            var count = await _client.GetStream().ReadAsync(buffer, Token).AsTask().WaitAsync(patience, Token);
            return int.Parse(Encoding.ASCII.GetString(buffer, 0, count).Split(' ')[1], CultureInfo.InvariantCulture);
        }

        public void Dispose() => _client.Dispose();
    }
}
