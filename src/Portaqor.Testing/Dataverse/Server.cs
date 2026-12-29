using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Portaqor.Testing;

/// <summary>The HTTP side of <see cref="FakeDataverse"/>.</summary>
internal sealed class Server(FakeDataverse d)
{
    private readonly ConcurrentDictionary<string, Usage> _usage = new();

    /// <summary>For <see cref="FakeDataverse.RepeatReads"/>.</summary>
    private readonly ConcurrentDictionary<string, ApiResponse> _answers = new(StringComparer.Ordinal);

    /// <summary>Requests of one application, for the service limits.</summary>
    private sealed class Usage
    {
        public readonly Queue<long> Recent = new();
        public int Running;
    }

    public static WebApplication Build(FakeDataverse d, IPEndPoint listen, X509Certificate2? certificate)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Longer than every limit that this server applies itself.
            kestrel.Limits.MaxRequestLineSize = 1_000_000;
            kestrel.Limits.MaxRequestBufferSize = 2_000_000;
            kestrel.Limits.MaxRequestHeadersTotalSize = 1_000_000;
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Listen(listen, options =>
            {
                if (certificate is not null) options.UseHttps(certificate);
            });
        });
        var app = builder.Build();
        app.Run(new Server(d).HandleAsync);
        return app;
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!d.Available)
        {
            context.Abort();
            return;
        }
        var target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        if (target.StartsWith("/metadata/identity/oauth2/token", StringComparison.Ordinal))
        {
            await SendAsync(context, Identity(context.Request));
            return;
        }
        if (!target.StartsWith("/api/data/v", StringComparison.Ordinal))
        {
            await SendAsync(context, ApiResponse.Html(404, "404 - File or directory not found."));
            return;
        }

        var repeated = d.RepeatReads && context.Request.Method == "GET"
            ? $"{context.Request.Headers.Authorization}\n{context.Request.Headers["CallerObjectId"]}\n{context.Request.Headers["MSCRMCallerID"]}\n{context.Request.Headers["Prefer"]}\n{target}"
            : null;
        if (repeated is not null && _answers.TryGetValue(repeated, out var known))
        {
            if (d.Latency > TimeSpan.Zero) await Task.Delay(d.Latency, context.RequestAborted);
            await SendAsync(context, known);
            return;
        }

        var (request, application, batch, invalid) = await ReadRequestAsync(context, target);
        d.Requests.Add(request);
        try
        {
            if (application is null)
            {
                request.Status = 401;
                context.Response.Headers.WWWAuthenticate = $"Bearer authorization_uri={d.Url}{d.TenantId}/oauth2/authorize, resource_id={d.Url}";
                await SendAsync(context, ApiResponse.Html(401));
                return;
            }
            var answer = await AnswerAsync(context, request, application, batch, invalid, target);
            if (repeated is not null && answer is { Status: 200 }) _answers[repeated] = answer;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            request.Aborted = true;
        }
        finally
        {
            request.Finish();
        }
    }

    private async ValueTask<(DataverseRequest, DataverseApplication?, Batch?, DataverseError?)> ReadRequestAsync(HttpContext context, string target)
    {
        var body = "";
        if (context.Features.GetRequiredFeature<IHttpRequestBodyDetectionFeature>().CanHaveBody)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            body = await reader.ReadToEndAsync(context.RequestAborted);
        }

        var headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var bearer = headers.GetValueOrDefault("Authorization");
        var request = new DataverseRequest(context.Request.Method, Relative(target), headers, body);
        Batch? batch = null;
        DataverseError? invalid = null;
        if (request.Address == "$batch")
            try
            {
                batch = new Batch(context.Request.ContentType ?? "", body);
                request.PartList = [.. batch.Parts];
            }
            catch (DataverseError error)
            {
                invalid = error;
            }
        var application = bearer?.StartsWith("Bearer ", StringComparison.Ordinal) == true ? d.ApplicationOf(bearer["Bearer ".Length..]) : null;
        request.Table = TableOf(request.Address);
        request.Caller = application?.Name ?? "";
        foreach (var part in request.PartList)
        {
            part.Table = TableOf(Relative(part.Address));
            part.Caller = request.Caller;
        }
        return (request, application, batch, invalid);
    }

    private async Task<ApiResponse?> AnswerAsync(HttpContext context, DataverseRequest request, DataverseApplication application, Batch? batch, DataverseError? invalid, string target)
    {
        var usage = _usage.GetOrAdd(application.Name, _ => new Usage());
        var running = Interlocked.Increment(ref usage.Running);
        try
        {
            if (d.Latency > TimeSpan.Zero) await Task.Delay(d.Latency, context.RequestAborted);
            var fault = d.Faults.Take(request);
            if (fault?.Before is { } wait) await wait(context.RequestAborted);
            if (fault?.Drop == true)
            {
                context.Abort();
                return null;
            }
            var response = fault?.Answer ?? Limit(context, usage, running) ?? TooLong(target);
            if (response is null)
                try
                {
                    if (invalid is not null) throw invalid;
                    lock (d.Store.Gate)
                    {
                        d.Generate();
                        // An unknown caller on the outer request of a batch is refused as well, although a known one changes nothing for the parts.
                        var principal = Impersonate(d, application, request.Headers, inBatch: false, out response);
                        request.ActingUser = principal?.Id ?? Guid.Empty;
                        if (principal is not null && batch is null)
                            response = d.Engine.Execute(new ApiRequest(request.Method, request.Address, request.Headers, request.Body, principal));
                    }
                    response ??= batch!.Run(d, application, new Preferences(request.Headers.GetValueOrDefault("Prefer")).ContinueOnError);
                }
                catch (DataverseError error)
                {
                    response = ApiResponse.Error(error);
                }

            if (response.Parts is { } parts) response = Batch.Join(response.Status, fault?.Parts?.Invoke(parts) ?? parts);
            if (fault?.Body is { } change) response = response with { Body = change(response.Body ?? "") };
            context.RequestAborted.ThrowIfCancellationRequested();
            if (fault?.DropAfter == true)
            {
                context.Abort();
                return null;
            }
            request.Status = response.Status;
            await SendAsync(context, response);
            return response;
        }
        finally
        {
            Interlocked.Decrement(ref usage.Running);
        }
    }

    private ApiResponse? Limit(HttpContext context, Usage usage, int running)
    {
        lock (usage)
        {
            var now = d.Time.GetTimestamp();
            while (usage.Recent.TryPeek(out var first) && d.Time.GetElapsedTime(first, now) >= TimeSpan.FromMinutes(5)) usage.Recent.Dequeue();
            var left = d.Limits.RequestsPerFiveMinutes - usage.Recent.Count;
            context.Response.Headers["x-ms-ratelimit-burst-remaining-xrm-requests"] = Math.Max(0, left - 1).ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["x-ms-ratelimit-time-remaining-xrm-requests"] = "1200.00";
            context.Response.Headers["x-ms-dop-hint"] = d.Limits.RecommendedRequests.ToString(CultureInfo.InvariantCulture);
            if (left > 0 && running <= d.Limits.ConcurrentRequests)
            {
                usage.Recent.Enqueue(now);
                return null;
            }
            var (code, message, wait) = left > 0
                ? ("0x80072326", $"Number of concurrent requests exceeded the limit of {d.Limits.ConcurrentRequests}.", TimeSpan.FromSeconds(1))
                : ("0x80072322", $"Number of requests exceeded the limit of {d.Limits.RequestsPerFiveMinutes} over time window of 300 seconds.",
                    usage.Recent.TryPeek(out var oldest) ? TimeSpan.FromMinutes(5) - d.Time.GetElapsedTime(oldest, now) : TimeSpan.FromMinutes(5));
            var response = ApiResponse.Error(new DataverseError(429, code, message));
            response.Headers["Retry-After"] = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return response;
        }
    }

    private ApiResponse? TooLong(string target)
    {
        var length = d.Url.ToString().Length - 1 + target.Length;
        return length <= d.Limits.AddressLength ? null : length > 32_768 ? ApiResponse.Html(414, "Request URL Too Long") : ApiResponse.Html(400, "Bad Request");
    }

    /// <summary>
    /// Finds who a request runs as. An empty header is ignored, so the application's own rights apply. A direct request with an unknown or malformed
    /// caller is refused; in a part of a batch that caller is ignored too. All of this was observed.
    /// </summary>
    public static Principal? Impersonate(FakeDataverse d, DataverseApplication application, IReadOnlyDictionary<string, string> headers, bool inBatch, out ApiResponse? refused)
    {
        var own = new Principal(d, application.UserId, null);
        var user = Caller(d, headers, inBatch, out refused);
        if (refused is not null) return null;
        if (user is null || user.Id == application.UserId) return own;
        if (!own.Has("prvActOnBehalfOfAnotherUser")) throw DataverseError.NoActingPrivilege(user.Id);
        // Observed: to act as the user of a portal the caller needs both privileges, also a person who is System Administrator.
        if (user["systemmanagedusertype"] is 1 && !own.Has("prvPortalApplication")) throw DataverseError.NoPortalPrivilege(user.Id);
        if (user["isdisabled"] is true)
            throw new DataverseError(403, "0x80040225", $"The specified user(Id = {user.Id}) is disabled. Consider enabling this user. Additional Details: ");
        return new Principal(d, user.Id, own);
    }

    private static DataverseRow? Caller(FakeDataverse d, IReadOnlyDictionary<string, string> headers, bool inBatch, out ApiResponse? refused)
    {
        refused = null;
        // Observed: "CallerObjectId" wins when both are sent.
        if (headers.GetValueOrDefault("CallerObjectId") is { Length: > 0 } entra)
        {
            var user = Guid.TryParse(entra, out var objectId)
                ? d.Store.All("systemuser").FirstOrDefault(u => u["azureactivedirectoryobjectid"] is Guid other && other == objectId)
                : null;
            if (user is null && !inBatch) refused = ApiResponse.Html(403);
            return user;
        }
        if (headers.GetValueOrDefault("MSCRMCallerID") is not { Length: > 0 } caller) return null;
        if (!Guid.TryParse(caller, out var id))
        {
            if (!inBatch) refused = ApiResponse.Html(403);
            return null;
        }
        var found = d.Store.Find("systemuser", id);
        if (found is null && !inBatch) refused = UnknownUser(id);
        return found;
    }

    private static ApiResponse UnknownUser(Guid id)
    {
        var text = $"Entity 'systemuser' With Id = {id} Does Not Exist";
        return ApiResponse.Json(new JsonObject
        {
            ["_error"] = new JsonObject
            {
                ["Code"] = "0x80040217", ["Description"] = text, ["DisplayText"] = "The requested record was not found.", ["ErrorCode"] = -2147220969,
                ["RedirectToEdit"] = false, ["SerializedEntity"] = "", ["SerializedException"] = text, ["Title"] = "Record Is Unavailable",
            },
        }, 404);
    }

    private ApiResponse Identity(HttpRequest request)
    {
        var client = request.Query["client_id"].ToString();
        var application = d.Applications.FirstOrDefault(a => client.Length == 0 || a.ClientId.ToString() == client);
        if (request.Headers["Metadata"] != "true" || application is null || request.Query["resource"].ToString().TrimEnd('/') != d.Url.ToString().TrimEnd('/'))
            return ApiResponse.Json(new JsonObject { ["error"] = "invalid_request", ["error_description"] = "Unknown client_id or resource, or no Metadata header." }, 400);
        return ApiResponse.Json(new JsonObject
        {
            ["access_token"] = d.Token(application.Name), ["client_id"] = application.ClientId.ToString(), ["expires_in"] = "3599", ["token_type"] = "Bearer",
            ["expires_on"] = d.Time.GetUtcNow().AddHours(1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ["resource"] = request.Query["resource"].ToString(),
        });
    }

    /// <summary>The address below <c>/api/data/v9.2/</c>, from a full, rooted or relative one.</summary>
    public static string Relative(string address)
    {
        var at = address.IndexOf("/api/data/v", StringComparison.Ordinal);
        var question = address.IndexOf('?', StringComparison.Ordinal);
        if (at < 0 || (question >= 0 && question < at)) return address.TrimStart('/');
        var start = address.IndexOf('/', at + "/api/data/v".Length);
        return start < 0 ? "" : address[(start + 1)..];
    }

    private string TableOf(string address)
    {
        var name = Uri.UnescapeDataString(address[..(address.IndexOfAny(['?', '(', '/']) is >= 0 and var end ? end : address.Length)]);
        return d.TableForSet(name)?.Name ?? name;
    }

    private static async Task SendAsync(HttpContext context, ApiResponse response)
    {
        context.Response.StatusCode = response.Status;
        foreach (var (name, value) in response.Headers) context.Response.Headers[name] = value;
        context.Response.Headers["OData-Version"] = "4.0";
        context.Response.Headers["x-ms-service-request-id"] = Guid.NewGuid().ToString();
        context.Response.Headers.CacheControl = "no-cache";
        if (response.Body is null) return;
        context.Response.ContentType = response.ContentType;
        var bytes = Encoding.UTF8.GetBytes(response.Body);
        if (context.Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.ContentEncoding = "gzip";
            using var packed = new MemoryStream();
            await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) await gzip.WriteAsync(bytes, context.RequestAborted);
            bytes = packed.ToArray();
        }
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}
