using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>A call of a page as the browser client sends it.</summary>
/// <param name="Host">The instance.</param>
/// <param name="Site">Its name in the address.</param>
/// <param name="Origin">Address of the portal.</param>
/// <param name="Token">Null for a visitor.</param>
/// <param name="Path">Such as <c>operations/case.read</c>.</param>
/// <param name="Input">An object, or JSON as text or bytes.</param>
internal sealed record PageCall(Uri Host, string Site, Uri Origin, string? Token, string Path, object Input)
{
    // One for all calls: a new connection for each would use up the ports of the machine.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false });

    /// <summary>Default: a new one.</summary>
    public string? Key { get; init; }

    public (string Name, byte[] Content)? File { get; init; }

    /// <summary>Spoils the request.</summary>
    public Action<HttpRequestMessage>? Change { get; init; }

    /// <summary>A contact's or visitor's key as the client makes it.</summary>
    public static string NewKey() => System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public async Task<PageAnswer> SendAsync(CancellationToken? aborted = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Host, $"/v1/{Site}/{Path}"));
        request.Headers.Add("Origin", Origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Portaqor-Client", "1.0.0");
        request.Headers.Add("Idempotency-Key", Key ?? NewKey());
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        HttpContent json = new ByteArrayContent(Input as byte[] ?? (Input is string text ? Encoding.UTF8.GetBytes(text) : JsonSerializer.SerializeToUtf8Bytes(Input, JsonSerializerOptions.Web)));
        json.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = json;
        // As a browser writes it: "input" is a Blob, which has a file name.
        if (File is var (name, content)) request.Content = new MultipartFormDataContent { { json, "input", "blob" }, { new ByteArrayContent(content), "file", name } };
        Change?.Invoke(request);
        return await PageAnswer.ReadAsync(await Http.SendAsync(request, aborted ?? TestContext.Current.CancellationToken));
    }
}
