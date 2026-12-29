using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Sigil;

namespace Portaqor.Pipeline;

/// <inheritdoc cref="IPageEdge"/>
/// <remarks>
/// A refusal is a value until the call exists, because an attack makes many of them and exceptions are slow. Later every refusal is an exception.
/// What depends on the registration is checked after the sign-in. Otherwise the answers would tell strangers which names are registered.
/// </remarks>
internal sealed partial class PageEdge(
    SiteRegistry sites,
    PortaqorSettings settings,
    Registrations registrations,
    StartupState startup,
    IPortalTokenVerifier tokens,
    PublicCalls publicCalls,
    AnswerRoom answers,
    CallFactory calls,
    IRequestJournal journal,
    TimeProvider time,
    ILogger<PageEdge> logger) : IPageEdge
{
    /// <summary>All unknown names count together, or a page could fill the memory of the limiter with invented ones.</summary>
    private const string UnknownName = "unknown";

    private static readonly TimeSpan CheckPause = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FullPause = TimeSpan.FromSeconds(1);

    private readonly CallLimiter<(SiteRuntime Site, Guid Contact, string Name)> _contacts = new(time);

    /// <summary>All page bodies that are held at once, of all calls.</summary>
    private readonly BodyBudget _bodies = new(64L * 1024 * 1024);

    public async Task RunAsync(HttpContext http, PageRoute route, Func<PageCaller, CancellationToken, Task> next)
    {
        PageHeaders.Protect(http.Response.Headers);
        var visit = new Visit(http, route, new CallTimings(time));
        Own(visit, PublicCalls.Network(http.Connection.RemoteIpAddress), "-", isPublic: true);
        try
        {
            var refusal = CheckOrigin(visit);
            if (refusal is null && HttpMethods.IsOptions(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            refusal ??= CheckHeaders(visit) ?? await IdentifyAsync(visit);
            if (refusal is null)
            {
                await CallAsync(visit, next);
                return;
            }

            journal.Refused(visit.Site, visit.Reference, refusal.Reason, refusal.Detail, http.Connection.RemoteIpAddress);
            await ErrorMapper.WriteAsync(http.Response, WithHint(visit, refusal.Error), visit.Reference, http.RequestAborted);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // Nobody is left to answer.
        }
        catch (Exception exception) when (!http.Response.HasStarted)
        {
            // Only from the edge itself. What happens to a call is answered in CallAsync.
            LogFailed(logger, visit.Reference, visit.Site?.Environment.Name ?? "-", visit.Site?.Name ?? "-", "unknown", exception);
            await ErrorMapper.WriteAsync(http.Response, ErrorMapper.Map(exception, mayRepeat: true), visit.Reference, http.RequestAborted);
        }
        finally
        {
            LeavePublic(visit);
            visit.Upload?.Dispose();
        }
    }

    /// <summary>Address, site and origin. It also answers a preflight, so an unknown site and a foreign origin look the same there.</summary>
    private Refusal? CheckOrigin(Visit visit)
    {
        var request = visit.Http.Request;
        var headers = visit.Http.Response.Headers;
        var site = visit.Site = request.RouteValues["site"] is string name ? sites.Find(name) : null;
        var isPreflight = HttpMethods.IsOptions(request.Method);
        var allowed = PageHeaders.AllowsOrigin(request, site, out var listed);
        if (listed is not null)
        {
            // Before the first refusal: without these headers the page cannot read it.
            PageHeaders.Share(headers, listed);
            if (isPreflight) PageHeaders.AllowCalls(headers);
        }

        // It has no data. The call after it is judged, and the page can then read why it was refused.
        if (isPreflight) return null;
        // A token in the address would be in the logs of every proxy on the way.
        if (request.QueryString.HasValue && !(visit.Route.Query is { } names && request.Query.All(value => names.Contains(value.Key) && value.Value.Count == 1)))
            return new(RefusalReason.QueryString, PageError.Invalid("$", visit.Route.Query is null ? "Send nothing in the query string." : $"The query string takes each of {string.Join(", ", visit.Route.Query.Order(StringComparer.Ordinal))} once."));
        if (site is null) return new(RefusalReason.UnknownSite, new(ErrorCode.Denied));
        return allowed ? null : new(RefusalReason.Origin, new(ErrorCode.Denied));
    }

    /// <summary>What every call must have, whoever sends it.</summary>
    private Refusal? CheckHeaders(Visit visit)
    {
        var request = visit.Http.Request;
        if (!PageHeaders.HasSupportedClient(request))
            return new(RefusalReason.ClientHeader, PageError.Invalid(PageHeaders.Client, "The client file of the page is missing or too old for this service, or too new."), PageHeaders.Client);
        if (!startup.IsChecked(visit.Site!.Environment)) return new(RefusalReason.NotReady, new(ErrorCode.Unavailable, RetryAfter: CheckPause));
        if (!PageHeaders.HasKnownType(request)) return new(RefusalReason.ContentType, new(ErrorCode.WrongType));
        if (!PageHeaders.TryReadInformation(request, registrations, out var information))
            return new(RefusalReason.ClientHeader, PageError.Invalid(PageHeaders.Information, "This is no object of declared fields with allowed values."), PageHeaders.Information);
        visit.Information = information;
        return null;
    }

    /// <summary>Finds out who asks and makes the call.</summary>
    private async ValueTask<Refusal?> IdentifyAsync(Visit visit)
    {
        var (request, site, cancellationToken) = (visit.Http.Request, visit.Site!, visit.Http.RequestAborted);
        var definition = visit.Definition = visit.Route.Definition?.Invoke(site);
        var authorization = request.Headers.Authorization;
        var jobKey = request.Headers[PageHeaders.JobKey];
        if (authorization.Count > 0)
        {
            // Two proofs, perhaps of two people.
            if (jobKey.Count > 0) return new(RefusalReason.Token, PageError.Invalid(PageHeaders.JobKey, "Send the token or the key of a job, not both."), "token and job key");
            if (PageHeaders.ReadBearer(authorization) is not { } token) return SignIn("other form of sign-in");
            var result = await tokens.VerifyAsync(site, token, cancellationToken);
            if (result is not TokenResult.Accepted accepted) return SignIn(((TokenResult.Refused)result).Reason.ToString());
            Accept(visit, new Originator(OriginatorKind.Contact, accepted.ContactId), null, accepted.ExpiresAt);
            return null;
        }

        var isPublic = definition?.Public is not null;
        if (!isPublic && !(visit.Route.AllowVisitors && jobKey.Count > 0)) return SignIn("no token");
        if (publicCalls.TakeAddress(visit.Http.Connection.RemoteIpAddress) is { } pause) return Limited(pause, "address, on this instance");
        byte[]? keyHash = null;
        if (definition is not OperationDefinition { ReadOnly: true })
        {
            var header = isPublic ? PageHeaders.RequestKey : PageHeaders.JobKey;
            if (request.Headers[header] is not [{ } key] || !RequestKeys.IsKey(key, ofVisitor: true))
                return new(RefusalReason.ClientHeader, PageError.Invalid(header, "Send 32 random bytes as 43 Base64url characters."), header);
            keyHash = RequestKeys.HashOfVisitor(key);
        }

        if (isPublic)
        {
            if (!publicCalls.TryEnter()) return Limited(FullPause, "all places for public calls are taken");
            visit.IsInside = true;
            if (await publicCalls.CountAddressAsync(site, definition!, visit.Http.Connection.RemoteIpAddress, cancellationToken) is { } wait) return Limited(wait, "address, on all instances");
        }

        Accept(visit, new Originator(OriginatorKind.Visitor), keyHash, null);
        return null;

        static Refusal SignIn(string detail) => new(RefusalReason.Token, new(ErrorCode.SignIn), detail);

        static Refusal Limited(TimeSpan pause, string detail) => new(RefusalReason.Limit, new(ErrorCode.Limited, RetryAfter: pause), detail);
    }

    private void Accept(Visit visit, Originator originator, byte[]? visitorKeyHash, DateTimeOffset? expiresAt)
    {
        var call = calls.Create(new CallStart
        {
            Kind = visit.Route.Kind,
            Name = visit.Route.Name,
            Site = visit.Site!,
            Originator = originator,
            VisitorKeyHash = visitorKeyHash,
            Reference = visit.Reference,
            Information = visit.Information,
            ClientAddress = visit.Http.Connection.RemoteIpAddress,
            Services = visit.Http.RequestServices,
            Definition = visit.Definition,
            ReadOnly = visit.Definition is OperationDefinition { ReadOnly: true },
            Timings = visit.Timings,
        });
        visit.Caller = new PageCaller
        {
            Http = visit.Http,
            Call = call,
            ExpiresAt = expiresAt,
            ReadAsync = (contract, cancellationToken) => ReadBodyAsync(visit, call, contract, cancellationToken),
            OpenFileAsync = cancellationToken => visit.Body!.OpenFileAsync(cancellationToken),
            UploadAsync = receive => UploadAsync(visit, receive),
        };
    }

    /// <summary>
    /// A public call holds no place while its body is read: the places are for calls that run, and anybody can send a body that stands still.
    /// </summary>
    private async Task<object> ReadBodyAsync(Visit visit, CallState call, InputContract contract, CancellationToken cancellationToken)
    {
        var hadPlace = visit.IsInside;
        LeavePublic(visit);
        var input = await visit.Body!.ReadAsync(call, contract, cancellationToken);
        if (hadPlace) EnterAgain(visit);
        return input;
    }

    /// <summary>
    /// The same for the file. A handler can read it while it runs, and then it holds a place while the file arrives. That is why uploads have a
    /// share of their own, which is held until the call ends.
    /// </summary>
    private async Task UploadAsync(Visit visit, Func<Task> receive)
    {
        if (!visit.IsInside)
        {
            await receive();
            return;
        }

        visit.Upload ??= publicCalls.TryUpload(visit.Http.Connection.RemoteIpAddress)
            ?? throw new PortaqorException(ErrorCode.Limited, "Too many files of visitors are on the way.") { RetryAfter = FullPause };
        LeavePublic(visit);
        await receive();
        EnterAgain(visit);
    }

    private void EnterAgain(Visit visit)
    {
        visit.IsInside = publicCalls.TryEnter();
        if (!visit.IsInside) throw new PortaqorException(ErrorCode.Limited, "All places for public calls are taken.") { RetryAfter = FullPause };
    }

    /// <summary>The call itself. From here on the journal gets it whatever happens.</summary>
    private async Task CallAsync(Visit visit, Func<PageCaller, CancellationToken, Task> next)
    {
        var (http, call) = (visit.Http, visit.Caller!.Call);
        using var scope = call.BeginLogScope();
        Exception cause;
        try
        {
            PrepareCall(visit);
            await next(visit.Caller, http.RequestAborted);
            journal.Completed(call, http.Response.StatusCode, null, null);
            return;
        }
        catch (Exception exception)
        {
            cause = exception;
        }

        LeavePublic(visit);
        call.IsBodyUnsent = visit.Body?.IsUnsent is true;
        if (http.RequestAborted.IsCancellationRequested && cause is OperationCanceledException)
        {
            journal.Completed(call, StatusCodes.Status499ClientClosedRequest, null, null);
            return;
        }

        var error = ErrorMapper.Map(cause, mayRepeat: !call.Effects.Possible, visit.Definition?.FailureDisclosure ?? FailureDisclosure.Full);
        var (status, code, _) = ErrorCodes.Describe(error.Code);
        // Everything that fails takes the same time, so that only the answer tells what happened, and it tells nothing.
        if (visit.Definition?.Public is not null && !http.Response.HasStarted) await publicCalls.HideTimeAsync(call.Timings, CancellationToken.None);
        journal.Completed(call, status, code, cause);
        // The page must not take half an answer for a whole one.
        if (http.Response.HasStarted) http.Abort();
        else await ErrorMapper.WriteAsync(http.Response, WithHint(visit, error), call.Reference, http.RequestAborted);
    }

    private void PrepareCall(Visit visit)
    {
        var (http, call) = (visit.Http, visit.Caller!.Call);
        var originator = OriginatorText.Of(call);
        var holder = call.IsPublic ? PublicCalls.Network(http.Connection.RemoteIpAddress) : $"{call.Site.Environment.Name}/{call.Site.Name}/{originator}";
        Own(visit, holder, originator, call.IsPublic);
        // Before anything is done for a caller whose answers wait already.
        if (answers.IsFull(holder)) throw new PortaqorException(ErrorCode.Unavailable, "Earlier answers to this caller still wait to be taken.");

        var isUnknown = visit.Definition is null && visit.Route.Definition is not null;
        if (call.Originator.ContactId is { } contact
            && _contacts.Take((call.Site, contact, isUnknown ? UnknownName : call.Name), visit.Definition?.PerMinute ?? settings.Limits.PerMinute) is { } pause)
            throw new PortaqorException(ErrorCode.Limited, "Too many calls of one contact.") { RetryAfter = pause };
        if (isUnknown) throw new PortaqorException(ErrorCode.Denied, "Nothing with this name is registered for the site.");
        if (HttpMethods.IsPost(http.Request.Method))
        {
            var most = visit.Definition?.BodyLimit ?? (call.IsPublic ? Math.Min(visit.Route.VisitorBodyLimit, visit.Route.BodyLimit) : visit.Route.BodyLimit);
            visit.Body = PageBody.Of(http.Request, most, visit.Definition?.File, _bodies, settings.Limits.Duration, time);
        }
    }

    /// <summary>
    /// Only the two refusals that an unknown name leads to, without and with a token. The text goes only to the page, because the name in it is that of
    /// the caller.
    /// </summary>
    private static PageError WithHint(Visit visit, PageError error) =>
        visit.Route.Hint is { } hint && visit.Definition is null && ((visit.Caller is null && error.Code is ErrorCode.SignIn) || (visit.Caller is not null && error.Code is ErrorCode.Denied))
            ? error with { Title = hint(visit.Site!) }
            : error;

    /// <summary>Says whose share of the room for waiting answers the answer of this request counts for.</summary>
    private static void Own(Visit visit, string holder, string originator, bool isPublic) => visit.Http.Features.Set(
        new AnswerOwner(visit.Site?.Environment.Name ?? "-", visit.Site?.Name ?? "-", originator, holder, visit.Reference, isPublic));

    private void LeavePublic(Visit visit)
    {
        if (visit.IsInside) publicCalls.Leave();
        visit.IsInside = false;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A page call failed before it began. Reference {Reference}, {Environment}/{Site}, originator {Originator}.")]
    private static partial void LogFailed(ILogger logger, string reference, string environment, string site, string originator, Exception exception);

    /// <summary>One request while the edge works on it.</summary>
    private sealed class Visit(HttpContext http, PageRoute route, CallTimings timings)
    {
        public HttpContext Http { get; } = http;

        public PageRoute Route { get; } = route;

        public CallTimings Timings { get; } = timings;

        public string Reference { get; } = Calls.Reference.New();

        public SiteRuntime? Site { get; set; }

        public IReadOnlyDictionary<string, string> Information { get; set; } = PageHeaders.NoInformation;

        public CallDefinition? Definition { get; set; }

        /// <summary>It has one of the places for public calls.</summary>
        public bool IsInside { get; set; }

        /// <summary>It has one of the uploads for visitors, until the call ends.</summary>
        public IDisposable? Upload { get; set; }

        public PageBody? Body { get; set; }

        public PageCaller? Caller { get; set; }
    }

    private sealed record Refusal(RefusalReason Reason, PageError Error, string? Detail = null);
}
