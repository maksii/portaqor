using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.Vestige;

namespace Portaqor.Admin;

/// <summary>
/// Everything below <c>/admin</c>. Each address goes through one of three doors: <see cref="Open"/> for what needs no session,
/// <see cref="Page"/> for reading and <see cref="Change"/> for everything that changes something. Signing out changes only the own session: it
/// is a <see cref="Post"/> that asks for no role, so it needs nothing but the database.
/// </summary>
internal sealed partial class AdminEndpoints(
    PortaqorSettings settings, StartupState startup, StaffSignIn signIn, StaffSessions sessions, StaffAudit audit, StaffView view, StaffActions actions, IEnumerable<StaffPage> pages, StaffData data, DataEndpoints tool,
    IRedactor redactor, SiteRegistry sites, ILogger<AdminEndpoints> logger) : IEndpointModule
{
    /// <summary>Set by the script of the page. A form or a link of another site cannot send it.</summary>
    public const string Header = "X-Portaqor-Staff";

    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; form-action 'self'; base-uri 'none'; " +
        "frame-ancestors 'none'; require-trusted-types-for 'script'; trusted-types 'none'";

    /// <summary>The originator of a request without a session.</summary>
    private const string Nobody = "staff:unknown";

    private readonly string _origin = settings.Admin!.PublicUrl.GetLeftPart(UriPartial.Authority);

    public void Map(IEndpointRouteBuilder endpoints)
    {
        // The host may demand a signed-in user of its own for all of its addresses. The staff page has its own sign-in.
        var admin = endpoints.MapGroup("/admin").ExcludeFromDescription().AllowAnonymous();
        foreach (var asset in StaffAsset.All) admin.MapGet($"/assets/{asset.Name}", (RequestDelegate)(http => GuardAsync(http, _ => WriteAsync(http, asset), whileStarting: true)));
        Open(admin, "/sign-in", signIn.BeginAsync);
        Open(admin, "/signin-oidc", signIn.CompleteAsync);
        Open(admin, "/signed-out", http => view.WriteAsync(http, StaffMessages.SignedOut));
        if (settings.Admin!.DataAudience is not null)
        {
            // For a program with a token of its own. A session means nothing here, so a page in the browser of staff cannot use it.
            foreach (var list in data.All.Where(list => settings.Admin.DataLists.Contains(list.Name))) Open(admin, $"/data/{list.Name}", http => tool.ListAsync(http, list));
            if (settings.Admin.DataLists.Contains("job")) Open(admin, "/data/jobs/{id:guid}", tool.JobAsync);
            if (settings.Admin.DataLists.Contains("overview")) Open(admin, "/data/overview", tool.OverviewAsync);
            Open(admin, "/data/{**rest}", http => DataEndpoints.WriteAsync(http, StatusCodes.Status404NotFound, "There is no such list."));
        }

        foreach (var page in pages) Page(admin, page.Path, page.ShowAsync);
        Page(admin, "/{**rest}", (_, _) => Task.FromResult<PageContent?>(null));
        foreach (var action in actions.All) Change(admin, action.Path, (http, staff) => actions.RunAsync(http, staff, action));
        Post(admin, "/api/sign-out", SignOutAsync);
    }

    private void Open(RouteGroupBuilder admin, string path, Func<HttpContext, Task> answer) => admin.MapGet(path, (RequestDelegate)(http => GuardAsync(http, answer)));

    private void Page(RouteGroupBuilder admin, string path, Func<PageRequest, CancellationToken, Task<PageContent?>> show) => Open(admin, path, async http =>
    {
        // The host may let scripts of other origins read all of its addresses. The browser names them here, but not for a link or a typed address.
        if (http.Request.Headers.Origin is { Count: > 0 } origin && origin != _origin)
        {
            await RefuseForeignAsync(http);
            return;
        }

        // Only the script of the overview sends the header with a GET.
        var isRefresh = http.Request.Headers[Header] == "1";
        if (await FindStaffAsync(http, isRefresh ? StaffUse.Refresh : StaffUse.Look) is not { } staff)
        {
            // A background refresh must never start an interactive sign-in.
            if (isRefresh)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            http.Response.Redirect(StaffSignIn.Address(settings.Admin!, http.Request).AbsoluteUri);
            return;
        }

        if (staff.Role is StaffRole.Viewer && path != "/{**rest}" && !settings.Admin!.ViewerPages.Contains(StaffPage.NameOf(path)))
        {
            await view.WriteAsync(http, StaffMessages.Restricted, staff);
            return;
        }

        await view.WriteAsync(http, await show(new PageRequest(http, staff, settings.Admin!), http.RequestAborted) ?? StaffMessages.NotFound, staff);
    });

    private void Change(RouteGroupBuilder admin, string path, Func<HttpContext, StaffSession, Task<StaffAnswer>> run) =>
        Post(admin, path, async http => await FindStaffAsync(http, StaffUse.Change) is { } staff ? await run(http, staff) : SessionEnded);

    /// <summary>For what the script of the page sends, and nothing else.</summary>
    private void Post(RouteGroupBuilder admin, string path, Func<HttpContext, Task<StaffAnswer>> run) => admin.MapPost(path, (RequestDelegate)(http => GuardAsync(http, async _ =>
    {
        if (!IsFromThisPage(http.Request))
        {
            await RefuseForeignAsync(http);
            return;
        }

        await WriteAsync(http, await run(http));
    })));

    /// <summary>All of it, because each part alone has a gap in some browser.</summary>
    private bool IsFromThisPage(HttpRequest request) =>
        request.Headers["Sec-Fetch-Site"] == "same-origin"
        && request.Headers.Origin == _origin
        && request.Headers[Header] == "1"
        && request.HasJsonContentType();

    private async Task RefuseForeignAsync(HttpContext http)
    {
        // Whose browser sent it. Only looked at: a forged request must neither renew nor end a session.
        string originator = Nobody;
        try
        {
            if (await sessions.FindOwnerAsync(http, http.RequestAborted) is { } owner) originator = $"staff:{owner:D}";
        }
        catch (PortaqorException)
        {
            // Without the database it is refused all the same.
        }

        LogForeign(logger, http.Request.Method, http.Request.Path, sites.Primary.Name, originator, RequestJournal.Network(http.Connection.RemoteIpAddress, settings.Diagnostics.OmitNetwork));
        await WriteAsync(http, new StaffAnswer(StatusCodes.Status403Forbidden, "This request did not come from the staff page."));
    }

    /// <summary>Also remembers who it is, for what is logged when the address fails.</summary>
    private async Task<StaffSession?> FindStaffAsync(HttpContext http, StaffUse use)
    {
        var staff = await sessions.FindAsync(http, use, http.RequestAborted);
        if (staff is not null) http.Items[typeof(StaffSession)] = staff.By;
        return staff;
    }

    private static string Originator(HttpContext http) => http.Items[typeof(StaffSession)] as string ?? Nobody;

    private async Task<StaffAnswer> SignOutAsync(HttpContext http)
    {
        if (await sessions.FindOwnerAsync(http, http.RequestAborted) is not { } owner) return SessionEnded;
        http.Items[typeof(StaffSession)] = $"staff:{owner:D}";
        await sessions.EndAsync(http, http.RequestAborted);
        await audit.AddAsync(StaffAudit.SignOut, owner, null, AuditOutcome.Succeeded, [], http.RequestAborted);
        return new StaffAnswer(StatusCodes.Status200OK, "You are signed out.", "/admin/signed-out");
    }

    /// <summary>The same headers and the same handling of errors for every address.</summary>
    private async Task GuardAsync(HttpContext http, Func<HttpContext, Task> answer, bool whileStarting = false)
    {
        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers["X-Robots-Tag"] = "noindex, nofollow";
        headers["Referrer-Policy"] = "same-origin";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        try
        {
            // Before that nobody has looked at the version of the database.
            if (whileStarting || startup.IsReady) await answer(http);
            else await FailAsync(http, StaffMessages.Starting, StaffMessages.StartingMessage);
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested)
        {
            // Nobody waits for the answer.
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable && !http.Response.HasStarted)
        {
            LogUnavailable(logger, http.Request.Path, exception.Message, sites.Primary.Name, Originator(http));
            await FailAsync(http, StaffMessages.Unavailable, "Portaqor could not reach the database or Dataverse. Nothing was changed. Try again later.");
        }
        catch (Exception exception) when (!http.Response.HasStarted)
        {
            var reference = Reference.New();
            LogFailed(logger, http.Request.Path, reference, redactor.Describe(exception), sites.Primary.Name, Originator(http));
            await FailAsync(http, StaffMessages.Failed(reference), $"Check the current status before trying again. Give your administrator reference {reference}.");
        }
    }

    private async Task FailAsync(HttpContext http, PageContent page, string message)
    {
        if (!HttpMethods.IsGet(http.Request.Method) || http.Request.Path.StartsWithSegments(DataEndpoints.Path))
        {
            await WriteAsync(http, new StaffAnswer(page.Status, message));
            return;
        }

        // Somebody who is signed in can sign out from this page too, for example at a shared computer while Dataverse is away.
        if (page == StaffMessages.Unavailable && startup.IsReady && await IsSignedInAsync(http)) page = StaffMessages.UnavailableSignedIn;
        await view.WriteAsync(http, page);
    }

    private async Task<bool> IsSignedInAsync(HttpContext http)
    {
        try
        {
            return await sessions.FindOwnerAsync(http, http.RequestAborted) is not null;
        }
        catch (PortaqorException)
        {
            // Without the database there is no signing out either.
            return false;
        }
    }

    private static StaffAnswer SessionEnded { get; } = new(StatusCodes.Status401Unauthorized, "Your session has ended. Sign in again.");

    private static Task WriteAsync(HttpContext http, StaffAnswer answer)
    {
        http.Response.StatusCode = answer.Status;
        return http.Response.WriteAsJsonAsync(new { answer.Message, answer.Next, answer.Field, answer.File }, JsonSerializerOptions.Web, http.RequestAborted);
    }

    private static async Task WriteAsync(HttpContext http, StaffAsset asset)
    {
        // Not secret and the same for everybody. The browser asks each time whether it changed.
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.ETag = asset.Tag;
        if (http.Request.Headers.IfNoneMatch == asset.Tag)
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        http.Response.ContentType = asset.ContentType;
        http.Response.ContentLength = asset.Content.Length;
        await http.Response.Body.WriteAsync(asset.Content, http.RequestAborted);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Method} {Path} was refused, because the request did not come from the staff page. {Environment}/-, {Originator}, from {Network}.")]
    private static partial void LogForeign(ILogger logger, string method, string path, string environment, string originator, string? network);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The staff page {Path} could not be answered: {Reason} {Environment}/-, {Originator}.")]
    private static partial void LogUnavailable(ILogger logger, string path, string reason, string environment, string originator);

    [LoggerMessage(Level = LogLevel.Error, Message = "The staff page {Path} failed. Reference {Reference}, {Environment}/-, {Originator}: {Error}")]
    private static partial void LogFailed(ILogger logger, string path, string reference, string error, string environment, string originator);
}

/// <summary>The answer to a change, shown as text by the script.</summary>
/// <param name="Status">HTTP status.</param>
/// <param name="Message">One or two sentences for the person.</param>
/// <param name="Next">Page to open afterwards. Null: the same one again.</param>
/// <param name="Field">Form field to correct, when the signed-in administrator submitted an invalid value.</param>
/// <param name="File">For the person to keep. The page stays open.</param>
internal sealed record StaffAnswer(int Status, string Message, string? Next = null, string? Field = null, StaffFile? File = null);

/// <param name="Name">Proposed to the browser.</param>
/// <param name="Type">Content type.</param>
/// <param name="Content">All of it.</param>
internal sealed record StaffFile(string Name, string Type, string Content);
