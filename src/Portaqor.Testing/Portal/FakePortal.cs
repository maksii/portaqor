using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Portaqor.Testing;

/// <summary>
/// One Power Pages site as Portaqor sees it: signing keys, tokens, and the two addresses under <c>/_services/auth</c>. The addresses work after
/// <see cref="StartAsync"/>; tokens can be made without a server.
/// </summary>
public sealed class FakePortal : IAsyncDisposable
{
    private const string Cookie = "FakePortalSession";
    private readonly ConcurrentDictionary<string, PortalContact> _sessions = new();
    private readonly List<PortalKey> _keys = [];
    private HttpFixture? _server;
    private string? _issuer;

    /// <summary>Creates a site with its first key.</summary>
    /// <param name="clientId">Client ID that a page sends. A site compares it without regard to case, but writes it into the token as it was sent.</param>
    /// <param name="issuer">Host name of the site. Default: host and port of the server, once it runs.</param>
    public FakePortal(string clientId = "portal-client", string? issuer = null)
    {
        ClientId = clientId;
        _issuer = issuer;
        Rotate();
    }

    /// <summary>The registered client ID.</summary>
    public string ClientId { get; }

    /// <summary>The issuer that tokens name: a host without <c>https://</c>.</summary>
    public string Issuer => _issuer ?? "portal.example.test";

    /// <summary>Value of the claim <c>scp</c>. It is the hosted portal, not the website row.</summary>
    public Guid PortalId { get; } = Guid.NewGuid();

    /// <summary>The key that signs now.</summary>
    public PortalKey Key => _keys[^1];

    /// <summary>All keys so far, oldest first.</summary>
    public IReadOnlyList<PortalKey> Keys => _keys;

    /// <summary>Clock of the site.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>How long its tokens count. A real site gives 15 minutes.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>False makes the token address answer as a site without a usable certificate does.</summary>
    public bool HasCertificate { get; set; } = true;

    /// <summary>Address of the site.</summary>
    public Uri Url => Server.Url;

    /// <summary>Address of the token endpoint.</summary>
    public Uri TokenUrl => new(Url, "/_services/auth/token");

    /// <summary>Address of the public key.</summary>
    public Uri PublicKeyUrl => new(Url, "/_services/auth/publickey");

    /// <summary>All requests the site got.</summary>
    public IReadOnlyList<ReceivedRequest> Requests => Server.Requests;

    /// <summary>Which requests to keep. May be set before the portal starts.</summary>
    public RequestCapture<ReceivedRequest> Capture
    {
        get;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            field = value;
            if (_server is not null) _server.Capture = value;
        }
    } = new();

    /// <summary>Forgets all retained requests.</summary>
    public void ClearRequests() => Server.Clear();

    /// <summary>Failures of the site's addresses.</summary>
    public FaultScript Faults => Server.Script;

    private HttpFixture Server => _server ?? throw new InvalidOperationException("Call StartAsync first.");

    /// <summary>Starts to sign with a new key. The site then publishes only that one.</summary>
    public PortalKey Rotate()
    {
        var key = new PortalKey();
        _keys.Add(key);
        return key;
    }

    /// <summary>A correct token that can still be changed.</summary>
    public PortalToken Create(PortalContact contact, string nonce = "") => new(Key.Rsa, Issuer, ClientId, contact, nonce, PortalId, Time.GetUtcNow(), TokenLifetime);

    /// <summary>A correct, signed token for a contact.</summary>
    public string Token(Guid contact) => Create(new PortalContact(contact)).Sign();

    /// <summary>
    /// Every wrong token that the evidence names. None of them may ever be accepted, with a clock tolerance of up to 60 seconds and a limit of 8 KB.
    /// </summary>
    public IReadOnlyList<HostileToken> HostileTokens(PortalContact contact)
    {
        PortalToken New() => Create(contact);
        string Changed(Action<PortalToken> change) => New().With(change).Sign();
        string Claim(string name, JsonNode? value) => Changed(t => t.Claims[name] = value);
        string Head(string name, JsonNode? value) => Changed(t => t.Header[name] = value);
        using var foreign = new PortalKey();
        var good = New().Sign().Split('.');
        var now = Time.GetUtcNow().ToUnixTimeSeconds();
        var id = contact.Id.ToString("D");
        var jwk = foreign.Rsa.ExportParameters(false);
        var claims = New().Claims.ToJsonString();
        var certificate = Convert.ToBase64String(X509(foreign));
        byte[] Hmac(byte[] data) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key.PublicPem), data);
        var symmetric = New().With(t => t.Header["alg"] = "HS256");
        var nobody = New().With(t => t.Header["alg"] = "none");

        return
        [
            // Signature
            new("signed with a foreign key", New().Sign(foreign.Rsa)),
            new("changed claims under the old signature", $"{good[0]}.{PortalToken.Base64(Encoding.UTF8.GetBytes(claims.Replace(id, Guid.NewGuid().ToString("D"), StringComparison.Ordinal)))}.{good[2]}"),
            new("signature of zeros", $"{good[0]}.{good[1]}.{PortalToken.Base64(new byte[256])}"),
            new("empty signature", $"{good[0]}.{good[1]}."),
            new("no signature part", $"{good[0]}.{good[1]}"),
            new("alg none", PortalToken.Seal(nobody.Header.ToJsonString(), claims, _ => [])),
            new("alg none with the old signature", PortalToken.Seal(nobody.Header.ToJsonString(), claims, _ => System.Buffers.Text.Base64Url.DecodeFromChars(good[2]))),
            new("public key used as HS256 secret", PortalToken.Seal(symmetric.Header.ToJsonString(), claims, Hmac)),
            new("RS512", New().With(t => t.Header["alg"] = "RS512").Sign(Key.Rsa, HashAlgorithmName.SHA512)),
            new("PS256", New().With(t => t.Header["alg"] = "PS256").Sign(Key.Rsa, padding: RSASignaturePadding.Pss)),
            new("alg missing", Changed(t => t.Header.Remove("alg"))),
            new("alg in lower case", Head("alg", "rs256")),
            new("key in the header (jwk)", New().With(t => t.Header["jwk"] = new JsonObject
            {
                ["kty"] = "RSA", ["n"] = PortalToken.Base64(jwk.Modulus!), ["e"] = PortalToken.Base64(jwk.Exponent!),
            }).Sign(foreign.Rsa)),
            new("key address in the header (jku)", New().With(t => t.Header["jku"] = new Uri(HostileKeys, "/jwks").ToString()).Sign(foreign.Rsa)),
            new("certificate address in the header (x5u)", New().With(t => t.Header["x5u"] = new Uri(HostileKeys, "/certificate").ToString()).Sign(foreign.Rsa)),
            new("certificate in the header (x5c)", New().With(t => t.Header["x5c"] = new JsonArray(certificate)).Sign(foreign.Rsa)),
            new("kid that names a file", New().With(t => t.Header["kid"] = "../../etc/passwd").Sign(foreign.Rsa)),

            // Header
            new("other typ", Head("typ", "at+jwt")),
            new("typ missing", Changed(t => t.Header.Remove("typ"))),
            new("unknown critical extension", Changed(t => (t.Header["crit"], t.Header["exp"]) = (new JsonArray("exp"), now))),

            // Issuer and audience
            new("other issuer", Claim("iss", "other.example.test")),
            new("issuer with https", Claim("iss", $"https://{Issuer}")),
            new("issuer with a slash", Claim("iss", $"{Issuer}/")),
            new("issuer missing", Changed(t => t.Claims.Remove("iss"))),
            new("other client ID", Changed(t => (t.Claims["aud"], t.Claims["appid"]) = ("other-client", "other-client"))),
            new("client ID in capitals", Changed(t => (t.Claims["aud"], t.Claims["appid"]) = (ClientId.ToUpperInvariant(), ClientId.ToUpperInvariant()))),
            new("empty client ID", Changed(t => (t.Claims["aud"], t.Claims["appid"]) = ("", ""))),
            new("audience missing", Changed(t => t.Claims.Remove("aud"))),
            new("several audiences", Claim("aud", new JsonArray(ClientId, "other-client"))),
            new("appid of another client", Claim("appid", "other-client")),
            new("appid missing", Changed(t => t.Claims.Remove("appid"))),

            // Time
            new("expired", Changed(t => (t.Claims["iat"], t.Claims["nbf"], t.Claims["exp"]) = (now - 1020, now - 1020, now - 120))),
            new("not valid yet", Changed(t => (t.Claims["iat"], t.Claims["nbf"], t.Claims["exp"]) = (now + 300, now + 300, now + 1200))),
            new("exp missing", Changed(t => t.Claims.Remove("exp"))),
            new("exp as text", Claim("exp", "never")),

            // Subject
            new("sub missing", Changed(t => t.Claims.Remove("sub"))),
            new("sub empty", Claim("sub", "")),
            new("sub of zeros", Claim("sub", Guid.Empty.ToString("D"))),
            new("sub in braces", Claim("sub", $"{{{id}}}")),
            new("sub without hyphens", Claim("sub", contact.Id.ToString("N"))),
            new("sub that is no ID", Claim("sub", "admin' or 1 eq 1")),
            new("sub as a list", Claim("sub", new JsonArray(id))),
            new("sub twice", New().SignText(New().Header.ToJsonString(), $"{claims[..^1]},\"sub\":\"{Guid.NewGuid()}\"}}")),

            // Form
            new("padding", string.Join('.', good.Select(part => part.PadRight((part.Length + 3) / 4 * 4, '=')))),
            new("standard Base64 characters", Swap(New)),
            new("four parts", string.Join('.', good.Append("AAAA"))),
            new("line break inside", $"{good[0]}.\r\n{good[1]}.{good[2]}"),
            new("larger than 8 KB", Claim("given_name", new string('x', 9000))),
            new("claims that are no JSON", New().SignText(New().Header.ToJsonString(), "sub=1")),
            new("claims that are a list", New().SignText(New().Header.ToJsonString(), $"[{claims}]")),
            new("empty text", ""),
            new("a word", "token"),
        ];
    }

    /// <summary>Address that hostile headers name. A test can point it to a receiver and prove that nobody asks for a key.</summary>
    public Uri HostileKeys { get; set; } = new("http://127.0.0.1:9");

    private static byte[] X509(PortalKey key)
    {
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(key.CertificatePem());
        return certificate.RawData;
    }

    // A signature always differs, but only some contain a character that the two alphabets write differently.
    private static string Swap(Func<PortalToken> create)
    {
        for (var i = 0; ; i++)
        {
            var text = create().With(t => t.Header["nonce"] = $"{i}").Sign();
            var signature = text[text.LastIndexOf('.')..];
            if (signature.AsSpan().ContainsAny('-', '_')) return text[..^signature.Length] + signature.Replace('-', '+').Replace('_', '/');
        }
    }

    // ------------------------------------------------------------------------------------------------ server

    /// <summary>Starts the site's addresses on a free port.</summary>
    public async Task<FakePortal> StartAsync()
    {
        _server = await HttpFixture.StartAsync(HandleAsync);
        _server.Capture = Capture;
        _issuer ??= Url.Authority;
        return this;
    }

    /// <summary>Signs a contact in and returns the value for a <c>Cookie</c> header.</summary>
    public string SignIn(PortalContact contact)
    {
        var session = Guid.NewGuid().ToString("N");
        _sessions[session] = contact;
        return $"{Cookie}={session}";
    }

    /// <summary>Ends every session.</summary>
    public void SignOutAll() => _sessions.Clear();

    private async Task HandleAsync(HttpContext context, ReceivedRequest received)
    {
        var (request, response) = (context.Request, context.Response);
        response.Headers.CacheControl = "private, no-cache, no-store, must-revalidate";
        response.Headers.Pragma = "no-cache";
        if (request.Path == "/_services/auth/publickey")
        {
            await WriteAsync(response, 200, "text/plain; charset=utf-8", Key.PublicPem);
            return;
        }
        if (request.Path != "/_services/auth/token" || request.Method != "POST")
        {
            await WriteAsync(response, 404, "text/html", "<html><body>Page not found</body></html>");
            return;
        }

        var form = System.Web.HttpUtility.ParseQueryString(received.Text);
        string Value(string name) => (request.Query.TryGetValue(name, out var value) ? value.ToString() : form[name]) ?? "";
        if (!_sessions.TryGetValue(request.Cookies[Cookie] ?? "", out var contact))
        {
            // Wrong parameters do not matter here: a signed-out visitor always gets this answer.
            if (request.Headers.XRequestedWith != "XMLHttpRequest")
            {
                response.Redirect($"/SignIn?ReturnUrl={Uri.EscapeDataString(request.Path)}");
                return;
            }
            response.Headers["X-Responded-JSON"] = new JsonObject
            {
                ["status"] = 401, ["headers"] = new JsonObject { ["location"] = $"{Url}SignIn?ReturnUrl=%2f_services%2fauth%2ftoken" },
            }.ToJsonString();
            response.StatusCode = 200;
            return;
        }

        var (client, state, nonce, type) = (Value("client_id"), Value("state"), Value("nonce"), Value("response_type"));
        var error = client.Length > 36 ? ("PortalSTS0010", "Client Id must be less than 36 characters.")
            : client.Length > 0 && !client.Equals(ClientId, StringComparison.OrdinalIgnoreCase) ? ("PortalSTS0001", "The client is not registered.")
            : state.Length > 20 ? ("PortalSTS0005", "State must be less than 20 characters.")
            : nonce.Length > 20 ? ("PortalSTS0006", "Nonce must be less than 20 characters.")
            : type is not ("" or "token") ? ("PortalSTS0007", "The response type is not supported.")
            : HasCertificate ? default((string Id, string Message)?) : ("PortalSTS0018", "The signing certificate is not available.");
        if (error is { } wrong)
        {
            await WriteAsync(response, 400, "application/json; charset=utf-8", new JsonObject
            {
                ["ErrorId"] = wrong.Id, ["ErrorMessage"] = wrong.Message, ["Timestamp"] = Time.GetUtcNow().ToString("u"), ["CorrelationId"] = Guid.NewGuid().ToString("D"),
            }.ToJsonString());
            return;
        }
        response.Headers["state"] = state;
        response.Headers["expires_in"] = TokenLifetime.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        // The site copies the client ID in the letter case in which it was sent.
        await WriteAsync(response, 200, "application/jwt; charset=utf-8", Create(contact, nonce).With(t => (t.Claims["aud"], t.Claims["appid"]) = (client, client)).Sign());
    }

    private static async Task WriteAsync(HttpResponse response, int status, string type, string text)
    {
        response.StatusCode = status;
        response.ContentType = type;
        await response.WriteAsync(text);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        foreach (var key in _keys) key.Dispose();
    }
}
