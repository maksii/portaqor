using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>
/// One address in front of the instances, as a load balancer without sticky sessions: each request goes to the next one, and each stream or
/// question of a contact to another instance than the one before. It can also hold answers back until they are complete.
/// </summary>
internal sealed class SwitchProxy : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = Timeout.InfiniteTimeSpan };

    private CancellationTokenSource _connections = new();
    private volatile Uri[] _targets;
    private readonly ConcurrentDictionary<Guid, int> _turns = new();
    private int _next;

    private SwitchProxy(WebApplication app, Uri target) => (_app, _targets) = (app, [target]);

    /// <summary>Where the next requests go, when there is one instance.</summary>
    public Uri Target { get => _targets[0]; set => _targets = [value]; }

    /// <summary>The instances that take turns. Empty answers 502, as when none is healthy.</summary>
    public IReadOnlyList<Uri> Targets { get => _targets; set => _targets = [.. value]; }

    /// <summary>Every accepted stream and question, in their order: who asked, and which instance answered.</summary>
    public ConcurrentQueue<Followed> Follows { get; } = new();

    /// <summary>Like a proxy that sends an answer only when it has all of it.</summary>
    public bool IsHolding { get; set; }

    /// <summary>A stream is passed on only after this time, so that there is a moment between two streams of a page.</summary>
    public TimeSpan StreamDelay { get; set; }

    /// <summary>Requests so far, by what they accept.</summary>
    public (int Streams, int Questions) Requests { get; private set; }

    public Uri Url => new(_app.Urls.Single());

    /// <summary>Breaks all connections in the middle, as when an instance is killed.</summary>
    public void Break() => Interlocked.Exchange(ref _connections, new CancellationTokenSource()).Cancel();

    public static async Task<SwitchProxy> StartAsync(Uri target)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        var proxy = new SwitchProxy(builder.Build(), target);
        proxy._app.Run(proxy.ForwardAsync);
        await proxy._app.StartAsync(TestContext.Current.CancellationToken);
        return proxy;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _client.Dispose();
        _connections.Dispose();
    }

    private async Task ForwardAsync(HttpContext http)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, _connections.Token);
        var isStream = http.Request.Headers.Accept == "text/event-stream";
        lock (_client) Requests = isStream ? (Requests.Streams + 1, Requests.Questions) : (Requests.Streams, Requests.Questions + 1);
        try
        {
            // Whole, so that it can be sent to the next instance when one does not accept a connection.
            using var content = new MemoryStream();
            await http.Request.Body.CopyToAsync(content, end.Token);
            if (isStream) await Task.Delay(StreamDelay, end.Token);
            // Who follows. Their turns are counted apart, or other requests in a steady rhythm could keep them on one instance.
            Guid? contact = http.Request.Method == "POST" && http.Request.Path.Value!.EndsWith("/events", StringComparison.Ordinal) ? SubjectOf(http.Request.Headers.Authorization.ToString()) : null;
            var turn = contact is { } follower ? _turns.AddOrUpdate(follower, 0, (_, last) => last + 1) : Interlocked.Increment(ref _next);
            var (response, target) = await SendAsync(http.Request, content.ToArray(), turn, end.Token);
            using var _ = response;
            if (response.IsSuccessStatusCode && contact is { } accepted) Follows.Enqueue(new Followed(accepted, target, isStream));
            http.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
                if (name is not "Transfer-Encoding") http.Response.Headers[name] = values.ToArray();
            http.Features.GetRequiredFeature<IHttpResponseBodyFeature>().DisableBuffering();
            await using var body = await response.Content.ReadAsStreamAsync(end.Token);
            var buffer = new byte[8192];
            while (await body.ReadAsync(buffer, end.Token) is > 0 and var count)
            {
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, count), end.Token);
                await http.Response.Body.FlushAsync(end.Token);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            if (http.Response.HasStarted) http.Abort();
            else http.Response.StatusCode = (int)HttpStatusCode.BadGateway;
        }
    }

    /// <summary>To the next instance, and to the one after it when the connection is refused: then nothing was sent.</summary>
    private async Task<(HttpResponseMessage Response, Uri Target)> SendAsync(HttpRequest incoming, byte[] content, int turn, CancellationToken cancellationToken)
    {
        var targets = _targets;
        for (var attempt = 1; ; attempt++)
        {
            if (targets.Length == 0) throw new HttpRequestException("No instance.");
            var target = targets[(uint)(turn + attempt - 1) % targets.Length];
            using var request = new HttpRequestMessage(new HttpMethod(incoming.Method), new Uri(target, incoming.Path + incoming.QueryString.ToString()))
            {
                Content = incoming.Method is "POST" or "PUT" ? new ByteArrayContent(content) : null,
            };
            foreach (var (name, values) in incoming.Headers)
            {
                if (name is "Host" or "Connection" or "Transfer-Encoding" or "Content-Length") continue;
                if (!request.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values!)) request.Content?.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values!);
            }

            try
            {
                var response = await _client.SendAsync(request, IsHolding ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return (response, target);
            }
            catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConnectionError && attempt < targets.Length)
            {
            }
        }
    }

    /// <summary>The contact of a portal token, which the instance has accepted.</summary>
    private static Guid SubjectOf(string authorization)
    {
        var parts = authorization.Split('.');
        return parts.Length == 3 && JsonElement.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1])).TryGetProperty("sub", out var subject) ? subject.GetGuid() : default;
    }
}

/// <summary>A stream or a question that an instance has accepted.</summary>
internal sealed record Followed(Guid Contact, Uri Target, bool IsStream);
