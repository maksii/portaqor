using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Portaqor.IntegrationTests.Rift;

/// <summary>Stands between Dataverse and the product and keeps what was sent and answered, because Mirage does not tell it.</summary>
internal sealed class HookRelay : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly ConcurrentQueue<Delivery> _deliveries = new();
    private int _lost;

    private HookRelay(WebApplication app) => _app = app;

    public Uri Url => new(_app.Urls.Single());

    /// <summary>The product. It can be another one after a restart.</summary>
    public Uri? Target { get; set; }

    public IReadOnlyList<Delivery> Deliveries => [.. _deliveries];

    public static async Task<HookRelay> StartAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options => options.Limits.MaxRequestBodySize = null).UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var relay = new HookRelay(app);
        app.Run(relay.PassOnAsync);
        await app.StartAsync(RiftWorld.Token);
        return relay;
    }

    /// <summary>The next answer gets lost: the product has done its work, and Dataverse sees 503.</summary>
    public void LoseNextAnswer() => Interlocked.Increment(ref _lost);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _http.Dispose();
    }

    private async Task PassOnAsync(HttpContext http)
    {
        const string path = "/v1/hooks/dataverse/changed";
        if (http.Request.Path != path)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!http.Request.HasJsonContentType())
        {
            http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        // Forward the original bytes. Decode a separate copy for assertions only.
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        buffer.Position = 0;
        using var reader = new StreamReader(buffer);
        var body = await reader.ReadToEndAsync(http.RequestAborted);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Target!, path))
        {
            Content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length),
        };
        request.Content.Headers.ContentType = new("application/json");
        foreach (var (name, value) in http.Request.Headers.Where(header => header.Key.StartsWith("x-", StringComparison.OrdinalIgnoreCase))) request.Headers.TryAddWithoutValidation(name, value.ToArray());
        using var answer = await _http.SendAsync(request, http.RequestAborted);
        var isLost = Interlocked.CompareExchange(ref _lost, 0, 1) == 1;
        _deliveries.Enqueue(new Delivery(body, http.Request.Headers.ContainsKey("x-ms-dynamics-msg-size-exceeded"), (int)answer.StatusCode, isLost));
        http.Response.StatusCode = isLost ? StatusCodes.Status503ServiceUnavailable : (int)answer.StatusCode;
    }

    /// <summary>A webhook and the status that the product gave.</summary>
    internal sealed record Delivery(string Body, bool IsCut, int Status, bool IsLost);
}
