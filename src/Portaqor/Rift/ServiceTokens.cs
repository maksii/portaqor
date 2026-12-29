using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.Configuration;

namespace Portaqor.Rift;

/// <summary>
/// The access token of one service. It is asked for once and used until shortly before its end, by all calls together. Safe for concurrent use.
/// </summary>
/// <remarks>
/// <c>createRequest</c>: Reads the secret or certificate each time, so a replaced one is used for the next token.<br/>
/// <c>sender</c>: Not disposed here.
/// </remarks>
internal sealed partial class ServiceTokens(string service, ServiceSettings settings, HttpMessageInvoker sender, Func<HttpRequestMessage> createRequest, TimeProvider time)
{
    private const int LargestAnswer = 64 * 1024;
    private static readonly TimeSpan Reserve = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private Token? _token;
    private Task<Token>? _asking;

    /// <remarks><c>refused</c>: A token that the service no longer accepts.</remarks>
    public async Task<string> GetAsync(string? refused, CancellationToken cancellationToken)
    {
        Task<Token> asking;
        lock (_lock)
        {
            if (_token is { } token && token.Value != refused && time.GetElapsedTime(token.Since) < token.Usable) return token.Value;
            _token = null;
            // One question for all who wait. It does not end when one of them goes away.
            asking = _asking is { IsCompleted: false } ? _asking : _asking = Task.Run(AskAsync, CancellationToken.None);
        }

        return (await asking.WaitAsync(cancellationToken)).Value;
    }

    private async Task<Token> AskAsync()
    {
        Token? granted = null;
        var since = time.GetTimestamp();
        using var limit = new CancellationTokenSource(settings.TokenTimeout, time);
        try
        {
            using var request = createRequest();
            using var response = await sender.SendAsync(request, limit.Token);
            await response.Content.LoadIntoBufferAsync(LargestAnswer, limit.Token);
            var body = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (response.StatusCode is HttpStatusCode.TooManyRequests || response.StatusCode >= HttpStatusCode.InternalServerError)
                throw new PortaqorException(ErrorCode.Unavailable, $"The token address of the service '{service}' answered {(int)response.StatusCode}.");
            granted = Read(response, body, since);
            return granted;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            var reason = exception is OperationCanceledException ? "did not answer in time" : "cannot be reached";
            throw new PortaqorException(ErrorCode.Unavailable, $"The token address of the service '{service}' {reason}. {(exception.InnerException as AddressRefusedException)?.Message}".TrimEnd(), exception);
        }
        finally
        {
            // The completed task would retain the token even when reuse is disabled.
            lock (_lock)
            {
                _token = granted?.Usable > TimeSpan.Zero ? granted : null;
                _asking = null;
            }
        }
    }

    private Token Read(HttpResponseMessage response, byte[] body, long since)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (response.IsSuccessStatusCode && Text(root, "access_token") is { } value && BearerToken().IsMatch(value)) return new Token(value, since, Usable(root));
            // Even the error field can echo credentials. Only repeat recognised OAuth errors.
            var error = Text(root, "error");
            var code = error is "invalid_request" or "invalid_client" or "invalid_grant" or "unauthorized_client" or "unsupported_grant_type" or "invalid_scope" ? error : "no reason";
            throw new PortaqorException(ErrorCode.Failed, $"The token address of the service '{service}' refused the sign-in: {(int)response.StatusCode}, {code}.");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // A parser exception can include part of the token response.
            throw new PortaqorException(ErrorCode.Failed, $"The token address of the service '{service}' answered {(int)response.StatusCode} without valid JSON.");
        }
    }

    /// <summary>OAuth names the lifetime, a managed identity the end. Both can be numbers or texts.</summary>
    private TimeSpan Usable(JsonElement answer)
    {
        var lifetime = Seconds(answer, "expires_in") is { } seconds ? TimeSpan.FromSeconds(seconds)
            : Seconds(answer, "expires_on") is { } end ? DateTimeOffset.FromUnixTimeSeconds(end) - time.GetUtcNow()
            : TimeSpan.FromMinutes(5);
        var usable = lifetime - (lifetime > 2 * Reserve ? Reserve : lifetime / 2);
        return settings.TokenReuse is { } reuse && reuse < usable ? reuse : usable;
    }

    private static long? Seconds(JsonElement answer, string name) => !answer.TryGetProperty(name, out var value) ? null
        : value.ValueKind is JsonValueKind.Number && value.TryGetInt64(out var number) && number is > 0 and < 100_000_000_000 ? number
        : value.ValueKind is JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text) && text is > 0 and < 100_000_000_000 ? text
        : null;

    private static string? Text(JsonElement answer, string name) => answer.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"\A[A-Za-z0-9._~+/-]+=*\z", RegexOptions.CultureInvariant)]
    private static partial Regex BearerToken();

    private sealed record Token(string Value, long Since, TimeSpan Usable);
}

/// <summary>The requests for tokens.</summary>
internal static class TokenRequests
{
    /// <summary>OAuth client credentials with a secret, or with a certificate that signs an assertion.</summary>
    public static HttpRequestMessage ClientCredentials(ServiceSettings settings, Func<CertificateSettings, string> assertion)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = settings.ClientId! };
        if (settings.Scope is { } scope) form["scope"] = scope;
        if (settings.Certificate is { } certificate)
        {
            form["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
            form["client_assertion"] = assertion(certificate);
        }
        else
        {
            form["client_secret"] = settings.ClientSecret.Value;
        }

        return new HttpRequestMessage(HttpMethod.Post, settings.TokenUrl) { Content = new FormUrlEncodedContent(form) };
    }

    /// <summary>
    /// The managed identity of the host. App Service, Functions and Container Apps name an address and a header in environment variables, a virtual
    /// machine has the fixed address of its metadata service, which <c>AZURE_POD_IDENTITY_AUTHORITY_HOST</c> can replace.
    /// </summary>
    public static HttpRequestMessage ManagedIdentity(ServiceSettings settings, Func<string, string?> variable)
    {
        const string everything = "/.default";
        var scope = settings.Scope!;
        var resource = scope.EndsWith(everything, StringComparison.Ordinal) ? scope[..^everything.Length] : scope;
        var query = $"resource={Uri.EscapeDataString(resource)}{(settings.ClientId is { } client ? $"&client_id={Uri.EscapeDataString(client)}" : "")}";
        if (variable("IDENTITY_ENDPOINT") is { Length: > 0 } endpoint && variable("IDENTITY_HEADER") is { Length: > 0 } header)
        {
            var platform = new HttpRequestMessage(HttpMethod.Get, new Uri($"{endpoint}?api-version=2019-08-01&{query}"));
            platform.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", header);
            return platform;
        }

        var host = variable("AZURE_POD_IDENTITY_AUTHORITY_HOST") is { Length: > 0 } other ? other.TrimEnd('/') : "http://169.254.169.254";
        var machine = new HttpRequestMessage(HttpMethod.Get, new Uri($"{host}/metadata/identity/oauth2/token?api-version=2018-02-01&{query}"));
        machine.Headers.TryAddWithoutValidation("Metadata", "true");
        return machine;
    }
}
