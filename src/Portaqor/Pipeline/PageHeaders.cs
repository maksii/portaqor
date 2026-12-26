using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Portaqor.Pipeline;

/// <summary>Names of the headers of the HTTP API, and those of every answer.</summary>
internal static class PageHeaders
{
    public const string Client = "Portaqor-Client";
    public const string Information = "Portaqor-Info";
    public const string JobKey = "Portaqor-Job-Key";
    public const string RequestKey = "Idempotency-Key";

    private static readonly StringValues NoStore = "no-store";
    private static readonly StringValues NoSniff = "nosniff";
    private static readonly StringValues SameOrigin = "same-origin";
    private static readonly StringValues NoReferrer = "no-referrer";
    private static readonly StringValues Origin = "Origin";
    private static readonly StringValues Exposed = "Retry-After, Content-Disposition";
    private static readonly StringValues Methods = "GET, POST";
    private static readonly StringValues Allowed = "authorization, content-type, idempotency-key, portaqor-client, portaqor-job-key, portaqor-info";
    private static readonly StringValues TwoHours = "7200";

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
