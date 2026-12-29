using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Portaqor.Echo;

/// <summary>
/// Browser WebSockets cannot set an Authorization header. A negotiated connection also puts a secret connection
/// token in the URL. Ask the Azure SDK for its redirect here and open that WebSocket with a header instead.
/// The browser supplies neither the service address nor any of the negotiation parameters.
/// </summary>
internal sealed class SignalRRelay(Uri endpoint) : IDisposable
{
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

    public void Dispose() => _client.Dispose();

    public async Task ConnectAsync(HttpContext http, RequestDelegate negotiate)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var upstream = new ClientWebSocket();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        try
        {
            stop.CancelAfter(TimeSpan.FromSeconds(10));
            if (!await OpenAsync(http, negotiate, upstream, stop.Token))
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            stop.CancelAfter(Timeout.InfiniteTimeSpan);
            using var browser = await http.WebSockets.AcceptWebSocketAsync();
            var incoming = CopyAsync(browser, upstream, stop.Token);
            var outgoing = CopyAsync(upstream, browser, stop.Token);
            await Task.WhenAny(incoming, outgoing);
            await stop.CancelAsync();
            await Task.WhenAll(incoming, outgoing);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException or HttpRequestException or JsonException)
        {
            // A closed WebSocket is a retryable loss. Never log a redirect or service response.
            if (!http.Response.HasStarted) http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    private async Task<bool> OpenAsync(HttpContext http, RequestDelegate negotiate, ClientWebSocket upstream, CancellationToken cancellationToken)
    {
        // Run the SDK's own negotiation route in process. A fresh context keeps client headers, cookies and query
        // parameters out of the service credential, including any identity that other middleware may have set.
        var local = new DefaultHttpContext { RequestServices = http.RequestServices, RequestAborted = cancellationToken };
        local.Request.Method = HttpMethods.Post;
        local.Request.Path = SignalREndpoint.Path + "/negotiate";
        local.Request.Scheme = Uri.UriSchemeHttps;
        local.Request.Host = new HostString("localhost");
        local.Request.ContentLength = 0;
        using var result = new MemoryStream();
        local.Response.Body = result;
        await negotiate(local);
        if (local.Response.StatusCode != StatusCodes.Status200OK) return false;
        result.Position = 0;
        using var document = await JsonDocument.ParseAsync(result, cancellationToken: cancellationToken);
        var reply = document.RootElement;
        if (!reply.TryGetProperty("url", out var url) || !TryDestination(url.GetString(), out var destination)
            || !reply.TryGetProperty("accessToken", out var token) || token.GetString() is not { Length: > 0 } credential) return false;
        upstream.Options.SetRequestHeader("Authorization", "Bearer " + credential);
        if (http.Request.Headers.Origin is [{ } origin]) upstream.Options.SetRequestHeader("Origin", origin);
        await upstream.ConnectAsync(destination, _client, cancellationToken);
        return true;
    }

    internal bool TryDestination(string? url, out Uri destination)
    {
        destination = endpoint;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var service) || service.Scheme != Uri.UriSchemeHttps
            || service.Authority != endpoint.Authority || service.UserInfo.Length != 0 || service.Fragment.Length != 0
            || service.AbsolutePath is not ("/client/" or "/client")) return false;
        var parameters = QueryHelpers.ParseQuery(service.Query);
        if (parameters.Keys.Any(key => key is not ("hub" or "asrs.op" or "asrs_request_id"))) return false;
        destination = new UriBuilder(service) { Scheme = Uri.UriSchemeWss }.Uri;
        return true;
    }

    private static async Task CopyAsync(WebSocket source, WebSocket target, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192].AsMemory();
        while (true)
        {
            var next = await source.ReceiveAsync(buffer, cancellationToken);
            if (next.MessageType == WebSocketMessageType.Close)
            {
                await target.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
                return;
            }

            await target.SendAsync(buffer[..next.Count], next.MessageType, next.EndOfMessage, cancellationToken);
        }
    }
}
