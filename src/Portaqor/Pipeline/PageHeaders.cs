using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Pipeline;

/// <summary>Names of the headers of the HTTP API, and those of every answer.</summary>
internal static class PageHeaders
{
    public const string Client = "Portaqor-Client";
    public const string Information = "Portaqor-Info";
    public const string JobKey = "Portaqor-Job-Key";
    public const string RequestKey = "Idempotency-Key";

    private const string Bearer = "Bearer ";
    private const int MaxInformation = 2048;

    public static readonly IReadOnlyDictionary<string, string> NoInformation = new Dictionary<string, string>();

    private static readonly StringValues NoStore = "no-store";
    private static readonly StringValues NoSniff = "nosniff";
    private static readonly StringValues SameOrigin = "same-origin";
    private static readonly StringValues NoReferrer = "no-referrer";
    private static readonly StringValues Origin = "Origin";
    private static readonly StringValues Exposed = "Retry-After, Content-Disposition";
    private static readonly StringValues Methods = "GET, POST";
    private static readonly StringValues Allowed = "authorization, content-type, idempotency-key, portaqor-client, portaqor-job-key, portaqor-info";
    private static readonly StringValues TwoHours = "7200";

    /// <summary>Only a listed origin may read the answer across origins. Same-origin requests can omit Origin.</summary>
    public static bool AllowsOrigin(HttpRequest request, SiteRuntime? site, out string? listed)
    {
        var origins = request.Headers.Origin;
        listed = site is not null && origins is [{ } origin] && site.HasOrigin(origin) ? origin : null;
        return listed is not null || (origins.Count == 0 && (request.Headers["Sec-Fetch-Site"] is not { Count: > 0 } from || from == "same-origin"));
    }

    public static bool HasSupportedClient(HttpRequest request) =>
        request.Headers[Client] is [{ } version] && ClientVersions.IsSupported(version);

    public static bool HasKnownType(HttpRequest request) => !HttpMethods.IsPost(request.Method) || PageBody.IsKnownType(request);

    public static string? ReadBearer(StringValues authorization) =>
        authorization is [{ } value] && value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) ? value[Bearer.Length..] : null;

    /// <summary>Reads <c>Portaqor-Info</c>: an object of texts. Every field must be declared and is checked by its declaration.</summary>
    public static bool TryReadInformation(HttpRequest request, Registrations registrations, [NotNullWhen(true)] out IReadOnlyDictionary<string, string>? information)
    {
        information = NoInformation;
        var header = request.Headers[Information];
        if (header.Count == 0) return true;
        information = null;
        if (header is not [{ Length: <= MaxInformation } text] || !Ascii.IsValid(text)) return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var reader = new Utf8JsonReader(Encoding.ASCII.GetBytes(text));
            if (!reader.Read() || reader.TokenType is not JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType is JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                if (!reader.Read() || reader.TokenType is not JsonTokenType.String || !registrations.Information.TryGetValue(name, out var field)
                    || field.Accept(reader.GetString()!) is not { } value || !fields.TryAdd(name, value))
                    return false;
            }

            // Also reads what follows the object, which must be nothing.
            if (reader.Read()) return false;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or a text with half a character.
            return false;
        }

        information = fields;
        return true;
    }

    /// <summary>For every answer under <c>/v1</c>, also a refusal.</summary>
    public static void Protect(IHeaderDictionary headers)
    {
        headers.CacheControl = NoStore;
        headers.XContentTypeOptions = NoSniff;
        headers["Cross-Origin-Resource-Policy"] = SameOrigin;
        headers["Referrer-Policy"] = NoReferrer;
        // Also without CORS headers, or a cache could give the answer for one origin to another.
        headers.Vary = Origin;
    }

    /// <summary>Lets the page read the answer. Also on errors: without it the page sees only that something failed.</summary>
    public static void Share(IHeaderDictionary headers, string origin)
    {
        headers.AccessControlAllowOrigin = origin;
        headers.AccessControlExposeHeaders = Exposed;
    }

    /// <summary>For the answer to a preflight. The browser keeps it for two hours.</summary>
    public static void AllowCalls(IHeaderDictionary headers)
    {
        headers.AccessControlAllowMethods = Methods;
        headers.AccessControlAllowHeaders = Allowed;
        headers.AccessControlMaxAge = TwoHours;
    }
}
