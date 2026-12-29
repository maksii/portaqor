using Microsoft.AspNetCore.Http;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Pipeline;

/// <summary>
/// The outer part of every route under <c>/v1</c>, up to the limits of the contact: query string, site, origin, client header, content
/// type and size, token or visitor key, limits. Singleton.
/// </summary>
internal interface IPageEdge
{
    /// <summary>
    /// Runs the checks and then <paramref name="next"/>. It writes CORS and security headers on every answer, turns every exception into
    /// problem details, and reports to the journal. Nothing of the body is read before <paramref name="next"/>.
    /// </summary>
    Task RunAsync(HttpContext http, PageRoute route, Func<PageCaller, CancellationToken, Task> next);
}

/// <summary>What a route needs.</summary>
/// <param name="Kind">Of the call.</param>
/// <param name="Name">
/// Name of the call for logs, journal and audit, such as <c>operation case.update</c> or <c>events</c>. A part of the address belongs in it only
/// when it has the form of a registered name.
/// </param>
/// <param name="Definition">Looks the registration up on the site. Null when the route has none.</param>
/// <param name="AllowVisitors">
/// A request without a token is accepted with <c>Portaqor-Job-Key</c>. For following and answering a public job.
/// </param>
/// <param name="BodyLimit">In bytes, when there is no registration.</param>
/// <param name="VisitorBodyLimit">
/// The same for a visitor, never more than <paramref name="BodyLimit"/>. Small, unless the route looks at the job key before it reads the body.
/// </param>
/// <param name="Query">
/// Names that the query string may have. Every other name is refused, and without them the whole query string: a token in it would be in the logs of every proxy.
/// </param>
/// <param name="Hint">Why <paramref name="Definition"/> finds nothing, for the developer of the page. Null outside Development.</param>
internal sealed record PageRoute(
    CallKind Kind, string Name, Func<SiteRuntime, CallDefinition?>? Definition = null, bool AllowVisitors = false, int BodyLimit = 65_536, int VisitorBodyLimit = 4096,
    IReadOnlySet<string>? Query = null, Func<SiteRuntime, string>? Hint = null);

/// <summary>Who is calling. Dies with the request.</summary>
internal sealed record PageCaller
{
    public required HttpContext Http { get; init; }

    /// <summary>
    /// Made by the edge as soon as it knows who asks, before the limits of the contact and before the body is read. So every refusal from then on
    /// has a call, and staff find it by its reference.
    /// </summary>
    public required CallState Call { get; init; }

    /// <summary>End of the token. A stream ends then. Null for a visitor.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// Reads a JSON body, or the first part of a multipart body, within the limit of the route, binds it and sets
    /// <see cref="CallState.Input"/>. Throws <see cref="ErrorCode.TooLarge"/>, <see cref="ErrorCode.WrongType"/> or
    /// <see cref="ErrorCode.Invalid"/>.
    /// </summary>
    public required Func<InputContract, CancellationToken, Task<object>> ReadAsync { get; init; }

    /// <summary>
    /// The part <c>file</c>, for a registration that takes one. Once, after <see cref="ReadAsync"/> and after the call is allowed.
    /// </summary>
    public Func<CancellationToken, Task<PageFile>> OpenFileAsync { get; init; } = static _ => throw new InvalidOperationException("This route takes no file.");

    /// <summary>
    /// Runs the part of the call that waits for the sender's file. A visitor's call takes one of the uploads for it and gives its place for
    /// public calls back meanwhile. Throws <see cref="ErrorCode.Limited"/> when no upload or, afterwards, no place is free.
    /// </summary>
    public Func<Func<Task>, Task> UploadAsync { get; init; } = static receive => receive();
}
