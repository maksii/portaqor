using System.Net;
using System.Net.Sockets;
using System.Text;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>Bodies of page calls that stand still, from visitors, whom nothing has proven, and what they must leave for everybody else.</summary>
public sealed class StalledBodyTests(PostgresFixture postgres)
{
    private const int Megabyte = 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Text(string Value);

    private sealed class Anybody : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
    }

    [Fact]
    public async Task A_visitor_whose_body_stands_still_holds_no_place_for_public_calls()
    {
        // Five places for public calls on this instance.
        await using var world = await StartAsync(bodyKb: 4, new() { ["Portaqor:Limits:PublicCapacityPercent"] = "1" });
        var stalled = new List<Socket>();
        try
        {
            for (var number = 0; number < 10; number++) stalled.Add(await SendAsync(world, $"203.0.113.{number}", 1000, "{"u8.ToArray()));
            // Nothing tells from outside that they are being read, so this waits well within the deadline.
            await Task.Delay(TimeSpan.FromSeconds(1), Token);

            Assert.Equal("200", (await RunAsync(world, "genuine")).Outcome);
        }
        finally
        {
            foreach (var socket in stalled) socket.Dispose();
        }
    }

    [Fact]
    public async Task Stalled_bodies_of_visitors_from_many_addresses_leave_room_for_the_next_visitor()
    {
        await using var world = await StartAsync(bodyKb: 1024);
        var almost = new byte[Megabyte - 1];
        almost.AsSpan().Fill((byte)' ');
        var stalled = new List<Socket>();
        try
        {
            // More than the half of all memory for bodies, which is what every visitor together may have.
            for (var number = 0; number < 80; number++) stalled.Add(await SendAsync(world, $"203.0.{number / 4}.1", Megabyte, almost));
            await Task.Delay(TimeSpan.FromSeconds(1), Token);

            Assert.Equal("200", (await RunAsync(world, new string('x', 2000))).Outcome);
            Assert.Equal("200", (await RunAsync(world, new string('x', 900_000))).Outcome);
        }
        finally
        {
            foreach (var socket in stalled) socket.Dispose();
        }
    }

    [Fact]
    public async Task A_page_body_that_stands_still_past_the_deadline_leaves_no_error()
    {
        await using var world = await StartAsync(bodyKb: 4, new() { ["Portaqor:Limits:Duration"] = "00:00:01", ["Portaqor:Limits:FailedPublicCall"] = "00:00:00.100" });

        // A visitor and a contact with a part of a JSON body, and a contact with a part of a form and of the file in it.
        var contact = $"Authorization: Bearer {world.Site().Portal.Token(PageWorld.Ada)}\r\nIdempotency-Key: stalled-body-0123456789\r\n";
        const string Json = "application/json";
        const string Form = "multipart/form-data; boundary=b";
        const string Input = "--b\r\nContent-Disposition: form-data; name=\"input\"\r\nContent-Type: application/json\r\n\r\n{";
        const string File = "--b\r\nContent-Disposition: form-data; name=\"input\"\r\nContent-Type: application/json\r\n\r\n{\"value\":\"a\"}\r\n"
            + "--b\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\nContent-Type: text/plain\r\n\r\nabc";
        foreach (var (operation, head, type, begin) in new[]
        {
            ("operations/echo", "", Json, "{"), ("operations/echo", contact, Json, "{"), ("operations/upload", contact, Form, Input), ("operations/upload", contact, Form, File),
        })
        {
            using var socket = await SendAsync(world, "203.0.113.9", 4000, Encoding.ASCII.GetBytes(begin), type, head, operation);
            var answer = await ReadToEndAsync(socket);
            Assert.True(answer.StartsWith("HTTP/1.1 503", StringComparison.Ordinal), $"{operation} {type} {begin.Length}: {answer}");
        }

        Assert.DoesNotContain(world.First.Logs.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) || entry.StartsWith("Critical", StringComparison.Ordinal));
        // The journal knows that each sender did not deliver, so none of them is logged as a fault of the service.
        Assert.Equal(4, world.Journal.Calls.Count);
        Assert.All(world.Journal.Calls, call => Assert.True(call.Call.IsBodyUnsent));
    }

    private const string JsonPart = "--b\r\nContent-Disposition: form-data; name=\"input\"\r\nContent-Type: application/json\r\n\r\n{\"value\":\"a\"}\r\n--b\r\n";
    private const string FilePart = JsonPart + "Content-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\nContent-Type: text/plain\r\n\r\nabc";

    [Theory]
    // The handler of an operation reads the file itself; a job stores it first.
    [InlineData("operations/complain", FilePart)]
    [InlineData("operations/complain", JsonPart)]
    [InlineData("jobs/report", FilePart)]
    public async Task Public_uploads_that_stand_still_do_not_take_all_places_for_public_calls(string route, string begin)
    {
        // Five places for public calls on this instance.
        await using var world = await StartAsync(bodyKb: 4, new() { ["Portaqor:Limits:PublicCapacityPercent"] = "1" });
        var stalled = new List<Socket>();
        try
        {
            for (var number = 0; number < 8; number++) stalled.Add(await UploadAsync(world, $"203.0.113.{number}", route, begin));
            await Task.Delay(TimeSpan.FromSeconds(1), Token);

            Assert.Equal("200", (await RunAsync(world, "genuine")).Outcome);
        }
        finally
        {
            foreach (var socket in stalled) socket.Dispose();
        }
    }

    [Theory]
    [InlineData("operations/complain", JsonPart)]
    [InlineData("jobs/report", FilePart)]
    public async Task A_public_upload_holds_no_place_for_public_calls_while_the_file_arrives(string route, string begin)
    {
        var release = new TaskCompletionSource();
        var waiting = 0;
        await using var world = await StartAsync(bodyKb: 4, new() { ["Portaqor:Limits:PublicCapacityPercent"] = "1" }, async () =>
        {
            Interlocked.Increment(ref waiting);
            await release.Task;
        });
        var stalled = new List<Socket>();
        try
        {
            for (var number = 0; number < 2; number++) stalled.Add(await UploadAsync(world, $"203.0.113.{number}", route, begin));
            await Task.Delay(TimeSpan.FromSeconds(1), Token);

            // All five places are still there: four calls that run, and one more.
            var running = Enumerable.Range(0, 4).Select(_ => world.RunAsync(null, "wait", new Text("a"), change: r => r.Headers.Add("X-Forwarded-For", "198.51.100.8"))).ToList();
            await Eventually.TrueAsync(() => Volatile.Read(ref waiting) == 4);
            Assert.Equal("200", (await RunAsync(world, "genuine")).Outcome);
            release.SetResult();
            Assert.All(await Task.WhenAll(running), answer => Assert.Equal("200", answer.Outcome));
        }
        finally
        {
            release.TrySetResult();
            foreach (var socket in stalled) socket.Dispose();
        }
    }

    [Fact]
    public async Task One_address_has_only_its_share_of_the_uploads_in_progress()
    {
        await using var world = await StartAsync(bodyKb: 4, new() { ["Portaqor:Limits:PublicCapacityPercent"] = "1" });
        using var first = await UploadAsync(world, "203.0.113.1", "operations/complain", FilePart);
        await Task.Delay(TimeSpan.FromSeconds(1), Token);
        using var second = await UploadAsync(world, "203.0.113.1", "operations/complain", FilePart);

        Assert.StartsWith("HTTP/1.1 429", await ReadToEndAsync(second), StringComparison.Ordinal);
    }

    private static Task<Socket> UploadAsync(PageWorld world, string from, string route, string begin) => SendAsync(
        world, from, 100_000, Encoding.ASCII.GetBytes(begin), "multipart/form-data; boundary=b", $"Idempotency-Key: {PageWorld.NewKey()}\r\n", route);

    private Task<PageWorld> StartAsync(int bodyKb, Dictionary<string, string?>? settings = null, Func<Task>? wait = null) => PageWorld.StartAsync(postgres, p =>
    {
        p.Operation<Text, Text>("upload").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt").Handle((_, input, _) => Task.FromResult(input));
        p.Operation<Text, Text>("echo").WithoutRecord("test").Allow(Rule.Custom<Anybody>())
            .Public(new PublicLimits(bodyKb, Seconds: 30, PerAddressPerMinute: 10_000, PerReferencePerHour: 10_000), input => "one").ReadOnly()
            .Handle((_, input, _) => Task.FromResult(input));
        p.Operation<Text, Text>("complain").WithoutRecord("test").Allow(Rule.Custom<Anybody>())
            .Public(new PublicLimits(4, Seconds: 30, PerAddressPerMinute: 10_000, PerReferencePerHour: 10_000), input => "one").AcceptsFile(1, ".txt")
            .Handle(async (c, input, ct) =>
            {
                await using var content = await c.File.OpenReadAsync(ct);
                await content.CopyToAsync(Stream.Null, ct);
                return input;
            });
        p.Job<Text, None>("report").WithoutRecord("test").Allow(Rule.Custom<Anybody>()).StartableByPages().AcceptsFile(1, ".txt")
            .Public(new PublicLimits(4, 30, 10_000, 10_000), input => "one").Handle((_, _, _) => Task.FromResult(None.Value));
        p.Operation<Text, Text>("wait").WithoutRecord("test").Allow(Rule.Custom<Anybody>())
            .Public(new PublicLimits(4, Seconds: 30, PerAddressPerMinute: 10_000, PerReferencePerHour: 10_000), input => "one").ReadOnly()
            .Handle(async (_, input, _) =>
            {
                if (wait is not null) await wait();
                return input;
            });
    },
        // The addresses of the visitors come through a proxy.
        new(settings ?? [])
        {
            ["Portaqor:Limits:PublicPerAddressPerMinute"] = "10000", ["Portaqor:Proxy:None"] = null, ["Portaqor:Proxy:KnownNetworks:0"] = "127.0.0.0/8",
        });

    private static Task<PageAnswer> RunAsync(PageWorld world, string value) =>
        world.RunAsync(null, "echo", new Text(value), change: request => request.Headers.Add("X-Forwarded-For", "198.51.100.7"));

    /// <summary>Sends the headers and a part of the body of a call from an address behind the proxy, and leaves the rest.</summary>
    private static async Task<Socket> SendAsync(PageWorld world, string from, int announced, byte[] part, string type = "application/json", string more = "", string operation = "operations/echo")
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, world.First.Url.Port, Token);
        var origin = world.Site().Portal.Url.GetLeftPart(UriPartial.Authority);
        var head = $"POST /v1/customers/{operation} HTTP/1.1\r\nHost: x\r\nOrigin: {origin}\r\nPortaqor-Client: 1.0.0\r\nX-Forwarded-For: {from}\r\n"
            + $"Portaqor-Request-Key: {PageWorld.NewKey()}\r\nContent-Type: {type}\r\nContent-Length: {announced}\r\n{more}\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(head), Token);
        for (var sent = 0; sent < part.Length;) sent += await socket.SendAsync(part.AsMemory(sent), Token);
        return socket;
    }

    /// <summary>The first line of what the server answers.</summary>
    private static async Task<string> ReadToEndAsync(Socket socket)
    {
        var buffer = new byte[4096];
        var count = await socket.ReceiveAsync(buffer, Token);
        return Encoding.ASCII.GetString(buffer, 0, count);
    }
}
