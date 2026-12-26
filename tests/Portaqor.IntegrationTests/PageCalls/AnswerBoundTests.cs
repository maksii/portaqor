using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Portaqor.IntegrationTests.Admin;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>
/// The one bound for answers that wait for their caller, whoever writes them: every endpoint of the product, the staff pages, explain, health, and
/// what a host maps beside them, in every form that ASP.NET Core can write an answer in.
/// </summary>
public sealed class AnswerBoundTests(PostgresFixture postgres)
{
    private const string Probe = "X-Probe";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The test takes the endpoints from the running host, so a new one is walked over without anybody naming it here. A probe inside the pipeline
    /// writes a large answer in its place, to a caller that reads nothing.
    /// </summary>
    [Fact]
    public async Task No_endpoint_keeps_an_answer_for_a_caller_that_reads_nothing()
    {
        await using var staff = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Live:SlowReader"] = "00:00:01" },
            services: all =>
            {
                all.AddSingleton<IStartupFilter, ProbeFilter>();
                SmallSendBuffer(all);
            },
            options: options => options with
            {
                EnvironmentName = Environments.Development,
                Map = app => app.MapGet("/own/anything", () => "of the host"),
            });
        var product = staff.Product;
        var endpoints = product.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        // The product's own calls, the staff pages, explain, health and the endpoint of the host are all among them.
        foreach (var expected in new[] { "/v1/{site}/events", "/v1/{site}/operations/{name}", "/v1/hooks/{caller}/{event}", "/v1/{site}/explain/{operation}", "/admin", "/health/ready", "/own/anything" })
            Assert.Contains(endpoints, endpoint => "/" + endpoint.RoutePattern.RawText!.Trim('/') == expected);

        var sockets = new List<Socket>();
        try
        {
            foreach (var endpoint in endpoints)
            {
                var path = "/" + Regex.Replace(endpoint.RoutePattern.RawText!, "\\{[^}]*\\}", "x").Trim('/');
                var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is [var first, ..] ? first : "GET";
                sockets.Add(await AskAndNeverReadAsync(product.Url, $"{method} {path} HTTP/1.1\r\nHost: {product.Url.Authority}\r\n{Probe}: 1\r\nContent-Length: 0\r\n\r\n"));
            }

            await Eventually.TrueAsync(() => BrokenOff(product) >= endpoints.Count, TimeSpan.FromSeconds(60), $"{endpoints.Count} answers broken off");
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }
    }

    /// <summary>
    /// Much more than the web server holds. Some forms are one write, which has a second more for each 32 KB of it, so not larger than a test
    /// can wait for.
    /// </summary>
    private const int Large = 512 << 10;

    private static readonly Dictionary<string, Func<IResult>> Forms = new()
    {
        ["bytes"] = () => Results.Bytes(new byte[4 << 20]),
        ["text"] = () => Results.Text(new string('x', Large)),
        ["json"] = () => Results.Json(Enumerable.Repeat(new string('x', 1000), Large / 1000)),
        ["problem"] = () => Results.Problem(new string('x', Large)),
        ["stream"] = () => Results.Stream(new MemoryStream(new byte[Large])),
        ["pieces"] = () => new Writes(async response =>
        {
            for (var i = 0; i < Large / 8192; i++) await response.Body.WriteAsync(new byte[8192], response.HttpContext.RequestAborted);
        }),
        ["writer"] = () => new Writes(async response =>
        {
            System.Buffers.BuffersExtensions.Write(response.BodyWriter, new byte[Large]);
            await response.BodyWriter.FlushAsync(response.HttpContext.RequestAborted);
        }),
        // As the calls of pages write theirs: with no token, so that only the product ends a write that waits.
        ["kept"] = () => new Writes(response => response.Body.WriteAsync(new byte[Large], CancellationToken.None).AsTask()),
        // Written and never flushed: the end of the request sends it.
        ["unflushed"] = () => new Writes(response =>
        {
            System.Buffers.BuffersExtensions.Write(response.BodyWriter, new byte[Large]);
            return Task.CompletedTask;
        }),
        ["file"] = () => new Writes(async response =>
        {
            var path = Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(path, new byte[Large]);
                await response.SendFileAsync(path, response.HttpContext.RequestAborted);
            }
            finally
            {
                File.Delete(path);
            }
        }),
        ["completed"] = () => new Writes(async response =>
        {
            System.Buffers.BuffersExtensions.Write(response.BodyWriter, new byte[Large]);
            await response.CompleteAsync();
        }),
    };

    [Theory]
    [MemberData(nameof(FormsAndProtocols))]
    public async Task An_answer_of_the_host_that_nobody_reads_is_broken_off(string form, bool isHttp2)
    {
        await using var product = await StartOwnAsync(isHttp2);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = product.Url };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/own/{form}");
        if (isHttp2) (request.Version, request.VersionPolicy) = (HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact);
        // Over HTTP/1.1 a socket of its own, because HttpClient reads ahead. Over HTTP/2 the client gives the stream no more window than it has read.
        using var socket = isHttp2 ? null : await AskAndNeverReadAsync(product.Url, $"GET /own/{form} HTTP/1.1\r\nHost: {product.Url.Authority}\r\n\r\n");
        using var response = isHttp2 ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token) : null;

        await Eventually.TrueAsync(() => BrokenOff(product) == 1, TimeSpan.FromSeconds(60), "the end of the answer");
        // The line of the break comes before the break, so the write ends a moment later.
        await Eventually.TrueAsync(() => product.Services.GetRequiredService<AnswerRoom>().Held == 0, what: "an empty room");
    }

    /// <summary>
    /// A client of HTTP/2 can give a stream all the window there is and then read nothing from the connection. The abort of the stream alone
    /// leaves the write waiting, with its room, until the web server gives up the whole connection, many minutes later.
    /// </summary>
    [Fact]
    public async Task An_answer_over_HTTP_2_that_waits_for_its_connection_gives_its_room_back()
    {
        await using var product = await StartOwnAsync(isHttp2: true);
        var path = Encoding.ASCII.GetBytes("/own/kept");
        var authority = Encoding.ASCII.GetBytes(product.Url.Authority);
        // The preface, SETTINGS with the largest window of a stream, the same for the connection, and one GET.
        byte[] request =
        [
            .. "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8,
            0, 0, 6, 4, 0, 0, 0, 0, 0, 0, 4, 0x7f, 0xff, 0xff, 0xff,
            0, 0, 4, 8, 0, 0, 0, 0, 0, 0x7f, 0xff, 0, 0,
            0, 0, (byte)(6 + path.Length + authority.Length), 1, 5, 0, 0, 0, 1,
            0x82, 0x86, 0x04, (byte)path.Length, .. path, 0x01, (byte)authority.Length, .. authority,
        ];
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await socket.ConnectAsync("127.0.0.1", product.Url.Port, Token);
        await socket.SendAsync(request, Token);

        var room = product.Services.GetRequiredService<AnswerRoom>();
        await Eventually.TrueAsync(() => BrokenOff(product) == 1, TimeSpan.FromSeconds(60), "the end of the answer");
        await Eventually.TrueAsync(() => room.Held == 0, what: "an empty room");
    }

    public static TheoryData<string, bool> FormsAndProtocols()
    {
        var data = new TheoryData<string, bool>();
        foreach (var form in Forms.Keys)
        {
            data.Add(form, false);
            data.Add(form, true);
        }

        return data;
    }

    [Theory]
    [InlineData("""{"<name>":1}""")]
    [InlineData("""{"part":{"<name>":1}}""")]
    public async Task A_field_name_of_a_megabyte_is_not_sent_back(string input)
    {
        var contact = Guid.CreateVersion7();
        await using var product = await Product.StartAsync(
            postgres, p => p.Operation<Outer, Outer>("note.save").WithoutRecord("A sample.").Allow(Rule.SignedIn()).Handle((_, value, _) => Task.FromResult(value)),
            new ProductOptions { Prepare = site => site.Dataverse.Add("contact", contact, new { fullname = "Ada" }) });
        using var client = product.Client(contact);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/customers/operations/note.save")
        {
            // Characters that JSON writes with six.
            Content = new StringContent(input.Replace("<name>", new string('<', 1_000_000), StringComparison.Ordinal), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", PageWorld.NewKey());

        using var answer = await client.SendAsync(request, Token);
        var body = await answer.Content.ReadAsByteArrayAsync(Token);

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.InRange(body.Length, 1, 4096);
    }

    [Fact]
    public async Task One_caller_holds_no_more_than_its_share_and_what_has_no_room_is_told_to_come_again()
    {
        await using var product = await StartOwnAsync(isHttp2: false, slowReader: "00:00:30");
        var room = product.Services.GetRequiredService<AnswerRoom>();
        var head = $"GET /own/bytes HTTP/1.1\r\nHost: {product.Url.Authority}\r\n\r\n";
        var sockets = new List<Socket>();
        try
        {
            // Two of them are the eight MB of one caller.
            for (var i = 0; i < 2; i++) sockets.Add(await AskAndNeverReadAsync(product.Url, head));
            await Eventually.TrueAsync(() => room.Held == 8 << 20, what: "a full share");

            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = product.Url };
            using var refused = await client.GetAsync("/own/bytes", Token);
            var body = await refused.Content.ReadAsStringAsync(Token);

            Assert.Equal((HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(5)), (refused.StatusCode, refused.Headers.RetryAfter!.Delta!.Value));
            Assert.Contains("\"code\":\"unavailable\"", body, StringComparison.Ordinal);
            Assert.Equal(8 << 20, room.Held);
            // Small answers need no room.
            using var small = await client.GetAsync("/health/ready", Token);
            Assert.Equal(HttpStatusCode.OK, small.StatusCode);
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }

        await Eventually.TrueAsync(() => room.Held == 0, what: "an empty room");
    }

    /// <summary>
    /// "Not available, come again" says that nothing has happened. A command that has run gets what the repetition with its key would get, and a
    /// query that can run again is told to come again.
    /// </summary>
    [Theory]
    [InlineData("note.save", HttpStatusCode.OK, "already_done")]
    [InlineData("note.read", HttpStatusCode.ServiceUnavailable, "unavailable")]
    public async Task An_answer_without_room_says_whether_the_call_has_run(string operation, HttpStatusCode status, string code)
    {
        var (contact, runs) = (Guid.CreateVersion7(), 0);
        Outer Large()
        {
            runs++;
            return new Outer(new Inner(new string('x', 100_000)));
        }

        await using var product = await Product.StartAsync(
            postgres,
            p =>
            {
                p.Operation<Outer, Outer>("note.save").WithoutRecord("A sample.").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(Large()));
                p.Operation<Outer, Outer>("note.read").WithoutRecord("A sample.").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => Task.FromResult(Large()));
            },
            new ProductOptions
            {
                Prepare = site => site.Dataverse.Add("contact", contact, new { fullname = "Ada" }),
                Services = all => all.AddSingleton(new AnswerRoom(70_000)),
            });
        // Answers of others have all the room.
        Assert.True(product.Services.GetRequiredService<AnswerRoom>().TryHold("others", 70_000, isPublic: false));
        using var client = product.Client(contact);
        var key = PageWorld.NewKey();

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/customers/operations/{operation}")
            {
                Content = new StringContent("""{"part":null}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Idempotency-Key", key);
            using var answer = await client.SendAsync(request, Token);
            var body = await answer.Content.ReadAsStringAsync(Token);

            Assert.Equal((status, status == HttpStatusCode.OK), (answer.StatusCode, answer.Headers.RetryAfter is null));
            Assert.Contains($"\"code\":\"{code}\"", body, StringComparison.Ordinal);
        }

        Assert.Equal(operation == "note.save" ? 1 : 2, runs);
    }

    private Task<Product> StartOwnAsync(bool isHttp2, string slowReader = "00:00:01") => Product.StartAsync(postgres, _ => { }, new ProductOptions
    {
        Settings = new Dictionary<string, string?> { ["Portaqor:Live:SlowReader"] = slowReader },
        Services = all =>
        {
            SmallSendBuffer(all);
            if (isHttp2) all.Configure<KestrelServerOptions>(options => options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http2));
        },
        Map = app =>
        {
            foreach (var (name, answer) in Forms) app.MapGet($"/own/{name}", answer);
        },
    });

    /// <summary>
    /// No send buffer of the kernel, which else takes much of an answer that nobody reads. And without the minimum data rate of Kestrel, which
    /// breaks off some answers of HTTP/1.1 by itself, so that only the bound of the product is seen here.
    /// </summary>
    private static void SmallSendBuffer(IServiceCollection services)
    {
        services.Configure<KestrelServerOptions>(options => options.Limits.MinResponseDataRate = null);
        services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = endpoint =>
        {
            var listening = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
            listening.SendBufferSize = 0;
            return listening;
        });
    }

    private static int BrokenOff(Product product) => product.Logs.ToString()!.Split("did not read").Length - 1;

    private static async Task<Socket> AskAndNeverReadAsync(Uri url, string head)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await socket.ConnectAsync("127.0.0.1", url.Port, Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes(head), Token);
        return socket;
    }

    private sealed record Outer(Inner? Part);

    private sealed record Inner(string Text);

    private sealed class Writes(Func<HttpResponse, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext.Response);
    }

    /// <summary>Registered after the product, so it runs inside what the product put first.</summary>
    private sealed class ProbeFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, following) =>
            {
                if (!http.Request.Headers.ContainsKey(Probe))
                {
                    await following(http);
                    return;
                }

                // More than the web server holds, and little enough that all of them together have room.
                if (http.Features.Get<IHttpResponseBodyFeature>() is AnswerBody) await http.Response.Body.WriteAsync(new byte[150_000], http.RequestAborted);
            });
            next(app);
        };
    }
}
