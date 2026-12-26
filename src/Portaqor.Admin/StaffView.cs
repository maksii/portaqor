using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Portaqor.Configuration;

namespace Portaqor.Admin;

/// <summary>What a page shows between header and footer.</summary>
internal sealed record PageContent(string Title, Html Body, int Status = StatusCodes.Status200OK);

/// <summary>Files of the page. They come from the assembly, so nothing depends on the folder or the static files of the host.</summary>
internal sealed record StaffAsset(string Name, string ContentType, byte[] Content)
{
    public static IReadOnlyList<StaffAsset> All { get; } = [Load("staff.css", "text/css"), Load("staff.js", "text/javascript"), Load("icon.svg", "image/svg+xml")];

    /// <summary>Changes with the content, so browsers never mix two versions.</summary>
    public string Tag { get; } = $"\"{Convert.ToHexStringLower(SHA256.HashData(Content))[..16]}\"";

    private static StaffAsset Load(string name, string contentType)
    {
        using var stream = typeof(StaffAsset).Assembly.GetManifestResourceStream($"Portaqor.Admin.Assets.{name}")!;
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return new StaffAsset(name, contentType, content);
    }
}

/// <summary>Writes complete pages. Singleton.</summary>
internal sealed class StaffView(PortaqorSettings settings)
{
    /// <summary>In the order of the menu.</summary>
    private static readonly (string Path, string Name)[] Menu =
    [
        ("/admin", "Overview"), ("/admin/jobs", "Jobs"), ("/admin/schedules", "Schedules"), ("/admin/incoming", "Incoming events"), ("/admin/webhooks", "Webhooks"),
        ("/admin/problems", "Problems"), ("/admin/audit", "Audit"), ("/admin/logging", "Detailed logging"), ("/admin/temporary", "Temporary data"),
    ];

    /// <param name="http">The request.</param>
    /// <param name="content">The page.</param>
    /// <param name="staff">Null for a page without a session. It has no menu.</param>
    public Task WriteAsync(HttpContext http, PageContent content, StaffSession? staff = null)
    {
        http.Response.StatusCode = content.Status;
        http.Response.ContentType = "text/html; charset=utf-8";
        return http.Response.WriteAsync(Document(http.Request.Path, content, staff).ToString(), http.RequestAborted);
    }

    private Html Document(string? path, PageContent content, StaffSession? staff) => Html.Of(
        $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{content.Title} - Portaqor</title>
        <link rel="icon" href="/admin/assets/icon.svg" type="image/svg+xml">
        <link rel="stylesheet" href="/admin/assets/staff.css">
        <script src="/admin/assets/staff.js" defer></script>
        </head>
        <body>
        <a class="skip" href="#main">Skip to content</a>
        <header class="top">
        <a class="brand" href="/admin">Portaqor</a>
        <span class="place">{string.Join(", ", settings.Environments.Select(environment => environment.Name))}</span>
        {(staff is null ? default : Account(staff))}
        </header>
        {(staff is null ? default : Navigation(path ?? ""))}
        <main id="main" tabindex="-1">
        <p id="result" class="result" role="status"></p>
        {Html.If(staff is { IsConfirmed: false }, () => Html.Of($"""<p class="note warn">Dataverse does not answer, so your role cannot be confirmed. You can look at everything, but nothing can be changed right now.</p>"""))}
        <h1>{content.Title}</h1>
        {content.Body}
        </main>
        {Html.If(staff is not null, () => Html.Of($"""
        <dialog id="confirm" aria-labelledby="confirm-text">
        <p id="confirm-text"></p>
        <div class="buttons"><button type="button" value="no">Go back</button><button type="button" class="primary" value="yes">Confirm</button></div>
        </dialog>
        <noscript><p class="note warn">Without JavaScript you can look at everything, but not change anything. Times are in UTC.</p></noscript>
        """))}
        </body>
        </html>
        """);

    private static Html Account(StaffSession staff) => Html.Of(
        $"""
        <div class="account"><span class="who">{staff.Name} <span class="role">{(staff.Role is StaffRole.Admin ? "Administrator" : "Viewer")}</span></span>
        <button type="button" data-post="/admin/api/sign-out">Sign out</button></div>
        """);

    private static Html Navigation(string path) => Html.Of(
        $"""
        <nav aria-label="Main"><ul>{Html.Join(Menu, item => Html.Of($"""<li><a href="{item.Path}"{Current(item.Path, path)}>{item.Name}</a></li>"""))}</ul></nav>
        """);

    private static Html Current(string item, string path) =>
        path == item || (item != "/admin" && path.StartsWith(item + "/", StringComparison.Ordinal)) || (item == "/admin/problems" && path == "/admin/reference")
            ? Html.Of($" aria-current=\"page\"") : default;
}

/// <summary>Pages for people without a session, and for errors.</summary>
internal static class StaffMessages
{
    public static PageContent NoRole { get; } = new(
        "No access",
        Html.Of($"""
            <p>You are signed in, but you may not open this page. It needs an enabled user in Dataverse with the security role "Portaqor Admin" or "Portaqor Viewer". Ask an administrator of your environment for one of them.</p>
            <p class="buttons"><a class="button" href="/admin/sign-in?another">Use another account</a></p>
            """),
        StatusCodes.Status403Forbidden);

    public static PageContent SignInUnavailable { get; } = new(
        "Not available right now",
        Html.Of($"""
            <p>Your role could not be read, because Dataverse or the database does not answer. Nobody new can sign in until it does.</p>
            <p class="buttons"><a class="button" href="/admin">Try again</a></p>
            """),
        StatusCodes.Status503ServiceUnavailable);

    public static PageContent SignedOut { get; } = new(
        "Signed out",
        Html.Of($"""
            <p>Your session here has ended. You may still be signed in to your organization in this browser.</p>
            <p class="buttons"><a class="button" href="/admin">Sign in again</a> <a class="button" href="/admin/sign-in?another">Use another account</a></p>
            """));

    public static PageContent Unavailable { get; } = Away(default);

    /// <summary>The same for somebody with a session, who must be able to end it.</summary>
    public static PageContent UnavailableSignedIn { get; } = Away(Html.Of($""" <button type="button" data-post="/admin/api/sign-out">Sign out</button>"""));

    public static PageContent NotFound { get; } = new(
        "Not found",
        Html.Of($"""<p>There is nothing at this address. A job, delivery or log entry may have been deleted after its time.</p>"""),
        StatusCodes.Status404NotFound);

    private static PageContent Away(Html more) => new(
        "Not available right now",
        Html.Of($"""
            <p>The page could not be loaded, because the database or Dataverse does not answer. Jobs that are stored are not lost.</p>
            <p class="buttons"><a class="button" href="">Try again</a>{more}</p>
            """),
        StatusCodes.Status503ServiceUnavailable);

    public static PageContent SignInFailed(string? reference) => new(
        "Sign-in failed",
        Html.Of($"""
            <p>The sign-in did not work. This happens when it takes longer than 15 minutes, or when the browser refuses cookies.</p>
            {Html.If(reference is not null, () => Html.Of($"""<p>If it happens again, give this number to the people who run the service: <strong class="code">{reference}</strong></p>"""))}
            <p class="buttons"><a class="button" href="/admin">Try again</a></p>
            """),
        StatusCodes.Status400BadRequest);

    public static PageContent Failed(string reference) => new(
        "Something went wrong",
        Html.Of($"""<p>The page could not be made. The log has the details under this number: <strong class="code">{reference}</strong></p>"""),
        StatusCodes.Status500InternalServerError);
}
