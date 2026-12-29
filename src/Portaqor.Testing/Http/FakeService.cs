using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Portaqor.Testing;

/// <summary>
/// An outside system, such as an ERP. It checks one kind of credential, runs handlers for its addresses, and performs a request with a known
/// <c>Idempotency-Key</c> only once.
/// <para>Without a handler a request is echoed: 200 with method, path and body as JSON.</para>
/// </summary>
public sealed class FakeService : IAsyncDisposable
{
    private readonly HttpFixture _server;
    private readonly Dictionary<string, Func<ReceivedRequest, JsonNode?>> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<JsonNode?>> _byKey = new();
    private readonly ConcurrentDictionary<string, byte> _tokens = new();
    private int _effects, _issued;

    private FakeService(HttpFixture server) => _server = server;

    /// <summary>Starts a service on a free loopback port.</summary>
    public static async Task<FakeService> StartAsync()
    {
        FakeService? service = null;
        service = new FakeService(await HttpFixture.StartAsync((context, request) => service!.HandleAsync(context, request), IsToken));
        return service;
    }

    /// <summary>Address of the service.</summary>
    public Uri Url => _server.Url;

    /// <summary>Token address of the OAuth client credentials flow.</summary>
    public Uri TokenUrl => new(Url, "/oauth2/token");

    /// <summary>Requests, without those to <see cref="TokenUrl"/>.</summary>
    public IReadOnlyList<ReceivedRequest> Requests => _server.Requests;

    /// <summary>Which requests to keep. Token requests are always excluded.</summary>
    public RequestCapture<ReceivedRequest> Capture
    {
        get => _server.Capture;
        set => _server.Capture = value;
    }

    /// <summary>Forgets all retained requests.</summary>
    public void ClearRequests() => _server.Clear();

    /// <summary>What to answer instead of the normal answer. It also applies to <see cref="TokenUrl"/>.</summary>
    public FaultScript Script => _server.Script;

    /// <summary>How often something was really done: accepted requests other than GET, repeats with the same key excepted.</summary>
    public int Effects => Volatile.Read(ref _effects);

    /// <summary>How many tokens were given out.</summary>
    public int TokensIssued => Volatile.Read(ref _issued);

    /// <summary>Name and value of the header every request needs, or null.</summary>
    public (string Name, string Value)? ApiKey { get; set; }

    /// <summary>User name and password for Basic authentication, or null.</summary>
    public (string User, string Password)? Basic { get; set; }

    /// <summary>Client and secret for <see cref="TokenUrl"/>, or null. With a value every request needs a token from there.</summary>
    public (string Id, string Secret)? Client { get; set; }

    /// <summary>Lifetime that the token answer names, in seconds.</summary>
    public int TokenLifetime { get; set; } = 3600;

    /// <summary>Answers a method and path. The result becomes the JSON body; null gives 204.</summary>
    public FakeService On(string method, string path, Func<ReceivedRequest, JsonNode?> handle)
    {
        _handlers[$"{method} {path}"] = handle;
        return this;
    }

    /// <summary>Makes all tokens invalid, as when a service restarts.</summary>
    public void RevokeTokens() => _tokens.Clear();

    private static bool IsToken(ReceivedRequest request) => request.Address.StartsWith("/oauth2/token", StringComparison.Ordinal);

    private async Task HandleAsync(HttpContext context, ReceivedRequest request)
    {
        if (IsToken(request))
        {
            var form = System.Web.HttpUtility.ParseQueryString(request.Text);
            var basic = request.Headers.GetValueOrDefault("Authorization");
            var right = Client is { } client && form["grant_type"] == "client_credentials"
                && ((form["client_id"] == client.Id && form["client_secret"] == client.Secret) || basic == Credentials(client.Id, client.Secret));
            if (!right)
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsJsonAsync(new { error = "invalid_client" });
                return;
            }
            var token = Guid.NewGuid().ToString("N");
            _tokens[token] = 0;
            Interlocked.Increment(ref _issued);
            await context.Response.WriteAsJsonAsync(new { access_token = token, token_type = "Bearer", expires_in = TokenLifetime });
            return;
        }

        var authorization = request.Headers.GetValueOrDefault("Authorization") ?? "";
        if ((ApiKey is { } key && request.Headers.GetValueOrDefault(key.Name) != key.Value)
            || (Basic is { } user && authorization != Credentials(user.User, user.Password))
            || (Client is not null && !(authorization.StartsWith("Bearer ", StringComparison.Ordinal) && _tokens.ContainsKey(authorization["Bearer ".Length..]))))
        {
            context.Response.StatusCode = 401;
            return;
        }

        var path = request.Address.Split('?')[0];
        var handler = _handlers.GetValueOrDefault($"{request.Method} {path}") ?? (r => new JsonObject { ["method"] = r.Method, ["path"] = r.Address, ["body"] = r.Text });
        JsonNode? Do()
        {
            if (request.Method != "GET") Interlocked.Increment(ref _effects);
            return handler(request);
        }
        var result = request.Method != "GET" && request.Headers.TryGetValue("Idempotency-Key", out var once)
            ? _byKey.GetOrAdd($"{request.Method} {path} {once}", _ => new Lazy<JsonNode?>(Do)).Value : Do();
        if (result is null) context.Response.StatusCode = 204;
        else
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(result.ToJsonString());
        }
    }

    private static string Credentials(string user, string password) => $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"))}";

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
