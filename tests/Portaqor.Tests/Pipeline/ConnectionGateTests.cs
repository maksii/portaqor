using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Pipeline;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.Tests.Pipeline;

/// <summary>A web server with a bound of 14 connections, so that 7 are served and every further one only gets an answer.</summary>
public sealed class ConnectionGateTests
{
    private const string Full = "HTTP/1.1 503 Service Unavailable\r\nRetry-After: 5\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
    private const string Healthy = "HTTP/1.1 200 OK\r\nCache-Control: no-store\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
    private const string NotReady = "HTTP/1.1 503 Service Unavailable\r\nCache-Control: no-store\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_connection_to_a_full_instance_gets_503_and_nothing_of_it_is_served()
    {
        var answers = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, measurements) =>
            {
                if (instrument.Meter == Telemetry.Meter && instrument.Name == "portaqor.connections.refused") measurements.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (answers) answers.Add((string)tags[0].Value!);
        });
        listener.Start();
        await using var server = await Server.StartAsync();
        await server.FillAsync();

        Assert.Equal(Full, await server.SendAsync("POST /hold HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\n\r\nabc"));
        Assert.Equal(Full, await server.SendAsync("GET /health/live/more HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.Equal(Full, await server.SendAsync("POST /health/live HTTP/1.1\r\nHost: a\r\n\r\n"));

        Assert.Equal(Server.Served, server.Entered);
        lock (answers) Assert.Equal(["503", "503", "503"], answers);
    }

    [Fact]
    public async Task The_health_checks_of_a_full_instance_are_answered()
    {
        await using var server = await Server.StartAsync();
        await server.FillAsync();

        Assert.Equal(Healthy, await server.SendAsync("GET /health/live HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.Equal(Healthy, await server.SendAsync("GET /health/ready HTTP/1.0\r\nHost: a\r\n\r\n"));
        server.TakesCalls = false;
        Assert.Equal(NotReady, await server.SendAsync("GET /health/ready HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.Equal(Healthy, await server.SendAsync("GET /health/started HTTP/1.0\r\nHost: a\r\n\r\n"));
        server.HasStarted = false;
        Assert.Equal(NotReady, await server.SendAsync("GET /health/started HTTP/1.0\r\nHost: a\r\n\r\n"));
        Assert.Equal(Healthy, await server.SendAsync("GET /health/live HTTP/1.1\r\nHost: a\r\n\r\n"));
    }

    [Fact]
    public async Task Nothing_behind_a_health_check_on_a_full_instance_is_served()
    {
        await using var server = await Server.StartAsync();
        await server.FillAsync();

        var answer = await server.SendAsync("GET /health/live HTTP/1.1\r\nHost: a\r\n\r\nGET /hold HTTP/1.1\r\nHost: a\r\n\r\n");

        Assert.Equal(Healthy, answer);
        Assert.Equal(Server.Served, server.Entered);
    }

    [Theory]
    // A handshake of TLS, and the preface of HTTP/2.
    [InlineData("\u0016\u0003\u0001\u0002\u0000\u0001\u0000")]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")]
    // No method, and a first line that does not end.
    [InlineData("get /health/live HTTP/1.1\r\n\r\n")]
    [InlineData("endless")]
    // And one that does not come.
    [InlineData("GE")]
    public async Task What_is_no_first_line_of_HTTP_1_is_closed_without_an_answer(string sent)
    {
        await using var server = await Server.StartAsync();
        await server.FillAsync();

        Assert.Equal("", await server.SendAsync(sent == "endless" ? "GET /" + new string('a', 2000) : sent));
        Assert.Equal(Server.Served, server.Entered);
    }

    [Fact]
    public async Task A_connection_that_ends_or_breaks_off_makes_room_again()
    {
        await using var server = await Server.StartAsync();
        for (var i = 0; i < 3 * Server.Bound; i++)
        {
            Assert.StartsWith("HTTP/1.1 200", await server.SendAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"), StringComparison.Ordinal);
        }

        // Broken off while their calls run.
        for (var i = 0; i < 3; i++)
        {
            await server.FillAsync();
            server.BreakOff();
            await Eventually.PassesAsync(async () =>
                Assert.StartsWith("HTTP/1.1 200", await server.SendAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"), StringComparison.Ordinal));
            await Eventually.TrueAsync(() => server.Running == 0);
        }

        await server.FillAsync();
    }

    private sealed class Server : IAsyncDisposable
    {
        public const int Bound = 14;
        public const int Served = 7;

        private readonly List<TcpClient> _held = [];
        private WebApplication _app = null!;
        private int _entered;
        private int _running;
        private int _open;

        public bool TakesCalls { get; set; } = true;

        public bool HasStarted { get; set; } = true;

        /// <summary>Calls of /hold that have reached the application, over all time.</summary>
        public int Entered => Volatile.Read(ref _entered);

        public int Running => Volatile.Read(ref _running);

        private int Port { get; set; }

        public static async Task<Server> StartAsync()
        {
            var server = new Server();
            var gate = new ConnectionGate(() => Bound, () => server.TakesCalls, () => server.HasStarted, NullLogger<ConnectionGate>.Instance, TimeProvider.System);
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Use(server.Counted).Use(gate.Use)));
            builder.Services.AddRoutingCore();
            server._app = builder.Build();
            server._app.MapGet("/", () => "ok");
            server._app.MapGet("/hold", async (HttpContext http) =>
            {
                Interlocked.Increment(ref server._entered);
                Interlocked.Increment(ref server._running);
                try
                {
                    await Task.Delay(Timeout.Infinite, http.RequestAborted);
                }
                finally
                {
                    Interlocked.Decrement(ref server._running);
                }
            });
            await server._app.StartAsync(Token);
            server.Port = new Uri(server._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
            return server;
        }

        /// <summary>As many calls as the instance serves, each on its own connection and without an end.</summary>
        public async Task FillAsync()
        {
            // A call that was broken off has ended a moment before the gate has its place back.
            await Eventually.TrueAsync(() => Volatile.Read(ref _open) == 0);
            var before = Entered;
            for (var i = 0; i < Served; i++)
            {
                var client = await ConnectAsync();
                await client.GetStream().WriteAsync("GET /hold HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), Token);
                _held.Add(client);
            }

            await Eventually.TrueAsync(() => Entered == before + Served);
        }

        public void BreakOff()
        {
            foreach (var client in _held)
            {
                client.LingerState = new LingerOption(true, 0);
                client.Dispose();
            }

            _held.Clear();
        }

        /// <summary>All that comes back until the server closes the connection.</summary>
        public async Task<string> SendAsync(string sent)
        {
            using var client = await ConnectAsync();
            var stream = client.GetStream();
            var received = new MemoryStream();
            using var late = CancellationTokenSource.CreateLinkedTokenSource(Token);
            late.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await stream.WriteAsync(Encoding.Latin1.GetBytes(sent), late.Token);
                var buffer = new byte[1024];
                for (int read; (read = await stream.ReadAsync(buffer, late.Token)) > 0;)
                {
                    received.Write(buffer, 0, read);
                    // The caller closes once it has an answer that says so.
                    if (Encoding.ASCII.GetString(received.ToArray()).Contains("Connection: close\r\n", StringComparison.Ordinal)) client.Client.Shutdown(SocketShutdown.Send);
                }
            }
            catch (IOException)
            {
                // Closed with bytes of ours unread.
            }

            return Encoding.ASCII.GetString(received.ToArray());
        }

        /// <summary>In front of the gate, so at 0 the gate holds no connection either.</summary>
        private ConnectionDelegate Counted(ConnectionDelegate next) => async connection =>
        {
            Interlocked.Increment(ref _open);
            try
            {
                await next(connection);
            }
            finally
            {
                Interlocked.Decrement(ref _open);
            }
        };

        public async ValueTask DisposeAsync()
        {
            BreakOff();
            await _app.DisposeAsync();
        }

        private async Task<TcpClient> ConnectAsync()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, Port, Token);
            return client;
        }
    }
}
