using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Portaqor.Testing;

/// <summary>One request that a fake server got.</summary>
public sealed class ReceivedRequest
{
    internal ReceivedRequest(int number, string method, string address, IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        Number = number;
        Method = method;
        Address = address;
        Headers = headers;
        Body = body;
    }

    /// <summary>Position, from 1.</summary>
    public int Number { get; }

    /// <summary>When it arrived.</summary>
    public DateTimeOffset At { get; } = DateTimeOffset.UtcNow;

    /// <summary>HTTP method.</summary>
    public string Method { get; }

    /// <summary>Path and query as sent.</summary>
    public string Address { get; }

    /// <summary>All headers, case-insensitive.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The body exactly as received, for signature checks.</summary>
    public byte[] Body { get; }

    /// <summary>The body as text.</summary>
    public string Text => Encoding.UTF8.GetString(Body);

    /// <summary>Status of the answer; 0 while none was sent.</summary>
    public int Status { get; internal set; }

    /// <summary>True when the caller gave up before the answer.</summary>
    public bool Aborted { get; internal set; }

    /// <inheritdoc />
    public override string ToString() => $"{Number}. {Method} {Address}: {Status}";
}

/// <summary>One scripted answer. Create it with the static members.</summary>
public sealed class Reply
{
    private Reply(Func<HttpContext, Task<bool>> run) => Run = run;

    /// <summary>Returns true when the normal answer of the server follows.</summary>
    internal Func<HttpContext, Task<bool>> Run { get; }

    /// <summary>The normal answer, for a script such as "fail twice, then work".</summary>
    public static Reply Normal() => new(_ => Task.FromResult(true));

    /// <summary>A status with a body and headers.</summary>
    public static Reply Status(int status, string body = "", string contentType = "text/plain", params (string Name, string Value)[] headers) => new(async context =>
    {
        context.Response.StatusCode = status;
        foreach (var (name, value) in headers) context.Response.Headers[name] = value;
        if (body.Length == 0) return false;
        context.Response.ContentType = contentType;
        await context.Response.WriteAsync(body, context.RequestAborted);
        return false;
    });

    /// <summary>429 or 503 with <c>Retry-After</c> in seconds.</summary>
    public static Reply Busy(int status, int retryAfterSeconds) => Status(status, headers: ("Retry-After", $"{retryAfterSeconds}"));

    /// <summary>A redirect, for example to a private address.</summary>
    public static Reply Redirect(string location, int status = 302) => Status(status, headers: ("Location", location));

    /// <summary>The normal answer after a wait.</summary>
    public static Reply After(TimeSpan delay) => new(async context =>
    {
        await Task.Delay(delay, context.RequestAborted);
        return true;
    });

    /// <summary>The normal answer when a task completes.</summary>
    public static Reply Until(Task task) => new(async context =>
    {
        await task.WaitAsync(context.RequestAborted);
        return true;
    });

    /// <summary>The connection ends without an answer.</summary>
    public static Reply Drop() => new(context =>
    {
        context.Abort();
        return Task.FromResult(false);
    });

    /// <summary>Headers at once, then the body in small pieces with a wait before each one.</summary>
    /// <param name="chunks">Number of pieces.</param>
    /// <param name="size">Bytes in one piece.</param>
    /// <param name="pause">Wait before each piece.</param>
    public static Reply SlowBody(int chunks, int size, TimeSpan pause) => new(async context =>
    {
        context.Response.ContentType = "application/octet-stream";
        await context.Response.StartAsync(context.RequestAborted);
        var chunk = new byte[size];
        chunk.AsSpan().Fill((byte)'x');
        for (var i = 0; i < chunks; i++)
        {
            await Task.Delay(pause, context.RequestAborted);
            await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
        return false;
    });

    /// <summary>Announces more bytes than it sends, then ends the connection.</summary>
    public static Reply CutBody(int announced, int sent) => new(async context =>
    {
        context.Response.ContentLength = announced;
        await context.Response.Body.WriteAsync(new byte[sent], context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        context.Abort();
        return false;
    });
}

/// <summary>Answers that a fake server gives instead of its normal ones, in the order in which they were added.</summary>
public sealed class FaultScript
{
    private readonly Lock _gate = new();
    private readonly LinkedList<(Reply Reply, Func<ReceivedRequest, bool>? When, bool Always)> _replies = [];

    /// <summary>Adds answers for the next requests, one each.</summary>
    public FaultScript Next(params Reply[] replies)
    {
        lock (_gate)
            foreach (var reply in replies) _replies.AddLast((reply, null, false));
        return this;
    }

    /// <summary>Adds an answer for all requests that fit, until <see cref="Clear"/>.</summary>
    public FaultScript Always(Reply reply, Func<ReceivedRequest, bool>? when = null)
    {
        lock (_gate) _replies.AddLast((reply, when, true));
        return this;
    }

    /// <summary>Returns to normal answers.</summary>
    public void Clear()
    {
        lock (_gate) _replies.Clear();
    }

    internal Reply? Take(ReceivedRequest request)
    {
        lock (_gate)
            for (var node = _replies.First; node is not null; node = node.Next)
            {
                if (node.Value.When?.Invoke(request) == false) continue;
                if (!node.Value.Always) _replies.Remove(node);
                return node.Value.Reply;
            }
        return null;
    }
}

/// <summary>The common part of the fake HTTP servers: a free loopback port, a log of all requests and scripted answers.</summary>
internal sealed class HttpFixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Queue<ReceivedRequest> _requests = [];
    private int _number;

    public RequestCapture<ReceivedRequest> Capture
    {
        get;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_requests)
            {
                field = value;
                while (_requests.Count > value.Limit) _requests.Dequeue();
            }
        }
    } = new();

    public FaultScript Script { get; } = new();
    public Uri Url { get; private set; } = null!;

    /// <summary>Largest body that is kept. A larger one is refused with 413.</summary>
    public long LargestBody { get; set; } = 64 * 1024 * 1024;

    public IReadOnlyList<ReceivedRequest> Requests
    {
        get
        {
            lock (_requests) return [.. _requests];
        }
    }

    public void Clear()
    {
        lock (_requests)
        {
            _requests.Clear();
            _number = 0;
        }
    }

    private HttpFixture(Func<HttpContext, ReceivedRequest, Task> handle, Func<ReceivedRequest, bool>? exclude)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(IPAddress.Loopback, 0);
        });
        _app = builder.Build();
        _app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            ReceivedRequest request;
            lock (_requests)
            {
                request = new ReceivedRequest(++_number, context.Request.Method, context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget,
                    context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body.ToArray());
                if (exclude?.Invoke(request) != true) Capture.Remember(_requests, request);
            }
            try
            {
                if (request.Body.Length > LargestBody) context.Response.StatusCode = 413;
                else if (Script.Take(request) is not { } reply || await reply.Run(context)) await handle(context, request);
                request.Status = context.Response.StatusCode;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException && context.RequestAborted.IsCancellationRequested)
            {
                request.Aborted = true;
            }
        });
    }

    public static async Task<HttpFixture> StartAsync(Func<HttpContext, ReceivedRequest, Task> handle, Func<ReceivedRequest, bool>? exclude = null)
    {
        var server = new HttpFixture(handle, exclude);
        await server._app.StartAsync();
        server.Url = new Uri(server._app.Urls.Single());
        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
