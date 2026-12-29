using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Portaqor.Definitions;

namespace Portaqor.Testing;

/// <summary>A file that a page sends or gets.</summary>
/// <param name="Name">File name.</param>
/// <param name="Content">Its bytes.</param>
/// <param name="ContentType">What the host answered. It is not sent, because the host looks at the content itself.</param>
public sealed record PageFile(string Name, byte[] Content, string? ContentType = null);

/// <summary>
/// Sends what the browser client of a page sends, with a new token of the fake portal for each request. Made by <see cref="PortaqorTestHost.PageClient"/>.
/// </summary>
public sealed class PageClient
{
    private readonly HttpClient _http;
    private readonly string _site;
    private readonly Guid? _contactId;

    internal PageClient(PortaqorTestHost host, HttpClient http, string site, Guid? contactId) => (Host, _http, _site, _contactId) = (host, http, site, contactId);

    internal PortaqorTestHost Host { get; }

    /// <summary>Calls an operation and returns its result.</summary>
    /// <param name="operation">Its name.</param>
    /// <param name="input">The input type of the operation, or an anonymous object with the same members. Null sends <c>{}</c>.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <exception cref="PageException">The host refused it, or the handler failed.</exception>
    public Task<TOutput> CallAsync<TOutput>(string operation, object? input = null, CancellationToken cancellationToken = default) =>
        CallWithAsync<TOutput>(operation, input, null, cancellationToken);

    /// <summary>Calls an operation that accepts a file.</summary>
    /// <inheritdoc cref="CallAsync{TOutput}(string, object?, CancellationToken)"/>
    public Task<TOutput> CallAsync<TOutput>(string operation, object? input, PageFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return CallWithAsync<TOutput>(operation, input, file, cancellationToken);
    }

    /// <summary>Calls an operation that returns a file.</summary>
    /// <inheritdoc cref="CallAsync{TOutput}(string, object?, CancellationToken)"/>
    public async Task<PageFile> DownloadAsync(string operation, object? input = null, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Post, $"operations/{operation}", input ?? new { }, NewKey(), null, false, cancellationToken);
        var disposition = response.Content.Headers.ContentDisposition ?? throw new PortaqorTestException($"The operation {operation} returned no file.");
        return new PageFile(
            disposition.FileNameStar ?? disposition.FileName?.Trim('"') ?? "", await response.Content.ReadAsByteArrayAsync(cancellationToken), response.Content.Headers.ContentType?.ToString());
    }

    /// <summary>Starts a job, or gets the one that runs already when the registration allows one at a time.</summary>
    /// <param name="job">Its name.</param>
    /// <param name="input">The input type of the job, or an anonymous object with the same members. Null sends <c>{}</c>.</param>
    /// <param name="cancellationToken">Ends the request, not the job.</param>
    /// <exception cref="PageException">The host refused it.</exception>
    public Task<PageJob> StartJobAsync(string job, object? input = null, CancellationToken cancellationToken = default) => StartWithAsync(job, input, null, cancellationToken);

    /// <summary>Starts a job that accepts a file.</summary>
    /// <inheritdoc cref="StartJobAsync(string, object?, CancellationToken)"/>
    public Task<PageJob> StartJobAsync(string job, object? input, PageFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StartWithAsync(job, input, file, cancellationToken);
    }

    /// <summary>Follows a live scope. When this returns, the host sends every later change.</summary>
    /// <param name="scope">Its registered name.</param>
    /// <param name="key">The ID of a record, or the key of the scope.</param>
    /// <param name="cancellationToken">Ends the opening. Dispose the stream to end it later.</param>
    /// <exception cref="PageException">The host refused the stream. When it refuses only the scope, <see cref="LiveUpdates.IsRefused"/> says so.</exception>
    public Task<LiveUpdates> FollowAsync(string scope, ScopeKey key, CancellationToken cancellationToken = default) =>
        OpenAsync(new { scopes = new[] { new { name = scope, key = key.Value } } }, null, cancellationToken, async (page, details, token) =>
        {
            using var response = await SendAsync(HttpMethod.Post, "presence", new { page, scopes = new[] { new { name = scope, key = key.Value, details } } }, null, null, false, token);
        });

    private async Task<TOutput> CallWithAsync<TOutput>(string operation, object? input, PageFile? file, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, $"operations/{operation}", input ?? new { }, NewKey(), null, false, cancellationToken, file);
        return Read<TOutput>(await response.Content.ReadAsByteArrayAsync(cancellationToken));
    }

    private async Task<PageJob> StartWithAsync(string job, object? input, PageFile? file, CancellationToken cancellationToken)
    {
        var key = NewKey();
        using var response = await SendAsync(HttpMethod.Post, $"jobs/{job}", input ?? new { }, key, null, false, cancellationToken, file);
        var body = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        return new PageJob(this, body.GetProperty("id").GetGuid(), _contactId is null ? key : null);
    }

    internal async Task<LiveUpdates> OpenAsync(object request, string? jobKey, CancellationToken cancellationToken, Func<Guid, object?, CancellationToken, Task>? setPresence = null) =>
        await LiveUpdates.OpenAsync(await SendAsync(HttpMethod.Post, "events", request, null, jobKey, true, cancellationToken), setPresence, Host.EventTimeout, cancellationToken);

    internal async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, string? idempotencyKey, string? jobKey, bool isStream, CancellationToken cancellationToken, PageFile? file = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(Host.Url, $"/v1/{_site}/{path}"));
        request.Headers.Add("Origin", Host.Portal.Url.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Portaqor-Client", "1.0.0");
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (jobKey is not null) request.Headers.Add("Portaqor-Job-Key", jobKey);
        if (_contactId is { } contact) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Host.Portal.Token(contact));
        if (isStream) request.Headers.Accept.ParseAdd("text/event-stream");
        if (body is not null)
        {
            var json = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, PortaqorJson.Plain));
            json.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = json;
            // As a browser writes it: the input is a blob, which has a file name.
            if (file is not null) request.Content = new MultipartFormDataContent { { json, "input", "blob" }, { new ByteArrayContent(file.Content), "file", file.Name } };
        }

        var response = await _http.SendAsync(request, isStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (response.IsSuccessStatusCode) return response;
        using (response) throw new PageException(response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>An operation without a result answers with an empty body or an empty object.</summary>
    internal static TValue Read<TValue>(byte[] json) => json.Length == 0 && typeof(TValue) == typeof(None) ? (TValue)(object)None.Value
        : JsonSerializer.Deserialize<TValue>(json, PortaqorJson.Plain) ?? throw NullAnswer<TValue>();

    internal static TValue Read<TValue>(JsonElement json) => json.Deserialize<TValue>(PortaqorJson.Plain) ?? throw NullAnswer<TValue>();

    private static PortaqorTestException NullAnswer<TValue>() => new($"The answer is null and not {typeof(TValue).Name}.");

    internal static string NewKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
