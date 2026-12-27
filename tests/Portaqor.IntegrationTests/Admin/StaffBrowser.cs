using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Text.Json;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>
/// What a browser does with the staff page: it keeps cookies for each host and sends the headers of a request from the page itself. It reaches the
/// product directly, although the page has a public address with TLS, as behind a proxy.
/// </summary>
/// <param name="product">Where it listens.</param>
/// <param name="publicUrl">The address in its settings.</param>
/// <param name="trust">Decides about the certificate of the identity provider. Null: only those that the machine trusts.</param>
internal sealed class StaffBrowser(Uri product, Uri publicUrl, RemoteCertificateValidationCallback? trust = null) : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = trust },
    });

    /// <summary>Cookies by authority and name.</summary>
    public Dictionary<(string Authority, string Name), string> Cookies { get; } = [];

    /// <summary>The value of every <c>Set-Cookie</c> header.</summary>
    public List<string> SetCookies { get; } = [];

    public string? Session
    {
        get => Cookies.GetValueOrDefault((publicUrl.Authority, "__Host-portaqor-staff"));
        set => Cookies[(publicUrl.Authority, "__Host-portaqor-staff")] = value!;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public Task<HttpResponseMessage> GetAsync(string address) => SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(publicUrl, address)));

    /// <summary>Follows redirects until there is a page.</summary>
    public async Task<(HttpStatusCode Status, Uri Address, string Text)> OpenAsync(string address)
    {
        var next = new Uri(publicUrl, address);
        for (var step = 0; step < 10; step++)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, next));
            if (response.Headers.Location is not { } location) return (response.StatusCode, next, await response.Content.ReadAsStringAsync(Token));
            next = new Uri(next, location);
        }

        throw new InvalidOperationException("The browser was sent around in circles.");
    }

    public async Task<object> ScheduleBodyAsync(string address)
    {
        var page = (await OpenAsync("/admin/schedules")).Text;
        var escaped = address.Replace(":", "%3A", StringComparison.Ordinal);
        var marker = $"data-post=\"{escaped}\" data-schedule=\"";
        var position = page.IndexOf(marker, StringComparison.Ordinal);
        var value = position == -1 ? "" : page[(position + marker.Length)..].Split('"', 2)[0];
        return new { schedule = value };
    }

    /// <summary>A change as the script of the page sends it. <paramref name="change"/> can spoil it.</summary>
    public async Task<(HttpStatusCode Status, string Message)> PostAsync(string address, object? body = null, Action<HttpRequestMessage>? change = null)
    {
        if (body is null && address.StartsWith("/admin/api/schedules/", StringComparison.Ordinal)) body = await ScheduleBodyAsync(address);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(publicUrl, address)) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add("Origin", publicUrl.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("X-Portaqor-Staff", "1");
        change?.Invoke(request);
        using var response = await SendAsync(request);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, JsonElement.Parse(text).GetProperty("message").GetString()!);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        var address = request.RequestUri!;
        if (address.Authority == publicUrl.Authority) request.RequestUri = new Uri(product, address.PathAndQuery);
        var cookies = string.Join("; ", Cookies.Where(cookie => cookie.Key.Authority == address.Authority).Select(cookie => $"{cookie.Key.Name}={cookie.Value}"));
        if (cookies.Length > 0) request.Headers.Add("Cookie", cookies);
        var response = await _http.SendAsync(request, Token);
        foreach (var header in response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
        {
            SetCookies.Add(header);
            var (name, value) = header.Split(';')[0].Split('=', 2) is [var first, var second] ? (first, second) : throw new FormatException(header);
            if (value.Length == 0) Cookies.Remove((address.Authority, name));
            else Cookies[(address.Authority, name)] = value;
        }

        return response;
    }

    public void Dispose() => _http.Dispose();
}
