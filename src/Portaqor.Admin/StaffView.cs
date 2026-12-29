using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Portaqor.Configuration;

namespace Portaqor.Admin;

/// <summary>What a page shows between header and footer.</summary>
internal sealed record PageContent(string Title, Html Body, int Status = StatusCodes.Status200OK, Html Tools = default);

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
    // The paths are drawn on the same 24 by 24 grid. Link text always names the destination.
    private static readonly (string Path, string Name, string Icon)[] Operations =
    [
        ("/admin", "Overview", "M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z"),
        ("/admin/jobs", "Jobs", "M3 5h18v14H3zM8 5V3h8v2M3 10h18M10 10v3h4v-3"),
        ("/admin/schedules", "Schedules", "M4 5h16v16H4zM8 3v4m8-4v4M4 10h16M8 14h2m4 0h2m-8 3h2"),
        ("/admin/incoming", "Incoming events", "M12 3v11m-4-4 4 4 4-4M7 8H5l-2 7v5h18v-5l-2-7h-2M3 15h4l2 2h6l2-2h4"),
        ("/admin/webhooks", "Webhooks", "M6 12h6l4-5m-4 5 4 5M6 12a2 2 0 1 1-4 0 2 2 0 0 1 4 0M21 6a2.5 2.5 0 1 1-5 0 2.5 2.5 0 1 1 5 0M21 18a2.5 2.5 0 1 1-5 0 2.5 2.5 0 1 1 5 0"),
    ];

    private static readonly (string Path, string Name, string Icon)[] Diagnostics =
    [
        ("/admin/reference", "Find a reference", "M17 10a7 7 0 1 1-14 0 7 7 0 0 1 14 0M15 15l6 6"),
        ("/admin/problems", "Problems", "M12 3 22 20H2zM12 9v4m0 3v.5"),
        ("/admin/audit", "Audit", "M8 5H4v16h16V5h-4M8 3h8v4H8zM8 14l3 3 5-6"),
        ("/admin/logging", "Detailed logging", "M3 4h18v16H3zM7 9l3 3-3 3m6 0h4"),
        ("/admin/temporary", "Temporary data", "M3 6h7l2 2h9v11H3zM3 11h18"),
        ("/admin/sessions", "Staff sessions", "M16 20v-1a6 6 0 0 0-12 0v1M14 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0M17 11l2 2 3-4"),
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
        <body class="{(staff is null ? "session" : "console")}">
        <a class="skip" href="#main">Skip to content</a>
        <header class="top">
        <div class="identity">
        <a class="brand" href="/admin">Portaqor</a>
        {Html.If(staff is not null, () => Html.Of($"""<div class="place"><span>{(settings.Environments.Count == 1 ? "Environment" : "Environments")}</span> <bdi>{string.Join(", ", settings.Environments.Select(environment => environment.Name))}</bdi></div>"""))}
        </div>
        {(staff is null ? default : Navigation(staff, path?.TrimEnd('/') ?? ""))}
        </header>
        <main id="main" tabindex="-1">
        <p id="result" class="result" role="status"></p>
        {Html.If(staff is { IsConfirmed: false }, () => Html.Of($"""<p class="note warn">Dataverse is unavailable. Portaqor cannot confirm your role, so {WhileOffline(staff!)}.</p>"""))}
        {Html.If(staff is not null, () => Html.Of($"""<noscript><p class="note warn">Times are in UTC. You can view and filter records. {(staff is { Role: StaffRole.Admin, IsConfirmed: true } ? "Enable JavaScript to make changes or sign out." : "Enable JavaScript to sign out.")}</p></noscript>"""))}
        <div class="heading">
        <h1>{content.Title}</h1>
        {content.Tools}
        {Html.If(staff is not null, () => Html.Of($"""<span class="timezone">{Icon("M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 7v5l3 2")}<span id="zone">UTC</span></span>"""))}
        </div>
        {content.Body}
        {Html.If(staff is not null, () => Html.Of($"""
        <dialog id="confirm" aria-labelledby="confirm-title confirm-text">
        <h2 id="confirm-title">Confirm action</h2>
        <p id="confirm-text"></p>
        {Reason(settings.Admin!)}
        <div class="buttons"><button type="button" value="no">Go back</button><button type="button" class="primary" value="yes">Confirm</button></div>
        </dialog>
        """))}
        </main>
        </body>
        </html>
        """);

    private string WhileOffline(StaffSession staff)
    {
        if (staff.Role is not StaffRole.Admin || settings.Admin!.DisabledActions.Contains("*")) return "nothing can be changed right now";
        return settings.Admin.DisabledActions.Count == 0
            ? "you can only cancel jobs, pause receivers, and end sessions or detailed logging right now"
            : "some or all actions are unavailable";
    }

    private Html Navigation(StaffSession staff, string path) => Html.Of(
        $"""
        <button type="button" id="menu" hidden aria-expanded="false" aria-controls="menu-panel">{Icon("M3 6h18M3 12h18M3 18h18")} Menu</button>
        <div id="menu-panel">
        <nav aria-label="Main">
        <div class="group">Operations</div><ul>{Links(Operations, path, staff)}</ul>
        <div class="group">Diagnostics</div><ul>{Links(Diagnostics, path, staff)}</ul>
        </nav>
        <div class="account">
        <div class="who"><bdi>{staff.Name}</bdi> <span class="role">{(staff.Role is StaffRole.Admin ? "Administrator" : "Viewer")}</span></div>
        <button type="button" disabled data-post="/admin/api/sign-out">{Icon("M10 4H4v16h6m-1-8h12m-4-4 4 4-4 4")} Sign out</button>
        </div>
        </div>
        """);

    private Html Links((string Path, string Name, string Icon)[] items, string path, StaffSession staff) => Html.Join(
        items.Where(item => staff.Role is StaffRole.Admin || settings.Admin!.ViewerPages.Contains(StaffPage.NameOf(item.Path["/admin".Length..]))),
        item => Html.Of(
        $"""<li><a href="{item.Path}"{Current(item.Path, path)}>{Icon(item.Icon)}{item.Name}</a></li>"""));

    /// <summary>Goes with every change into the audit.</summary>
    internal static Html Reason(AdminSettings admin, string id = "confirm-reason") => Html.Of(
        $"""
        <div class="field reason"><label for="{id}">{(admin.RequireReason ? "Reason or ticket number" : "Reason or ticket number (optional)")}</label>
        <input id="{id}" name="reason" autocomplete="off" maxlength="200" aria-describedby="{id}-hint"{Html.If(admin.RequireReason, () => Html.Of($" required"))}>
        <p class="hint" id="{id}-hint">Kept in the audit. Do not enter personal data.</p></div>
        """);

    internal static Html Icon(string drawing) => Html.Of(
        $"""<svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round"><path d="{drawing}"/></svg>""");

    private static Html Current(string item, string path) =>
        path.Equals(item, StringComparison.OrdinalIgnoreCase) || (item == "/admin/jobs" && path.StartsWith(item + "/", StringComparison.OrdinalIgnoreCase))
            ? Html.Of($" aria-current=\"page\"") : default;
}

/// <summary>Pages for people without a session, and for errors.</summary>
internal static class StaffMessages
{
    public static PageContent NoRole { get; } = new(
        "No access",
        Html.Of($"""
            <p>You signed in successfully, but your account does not have staff access. Ask your environment administrator to check that your Dataverse account is enabled and has the Portaqor Admin or Portaqor Viewer security role.</p>
            <p class="buttons"><a class="button" href="/admin/sign-in?another">Use another account</a></p>
            """),
        StatusCodes.Status403Forbidden);

    public static PageContent SignInUnavailable { get; } = new(
        "Not available right now",
        Html.Of($"""
            <p>Staff sign-in is temporarily unavailable. Portaqor needs access to Dataverse to check your role and to the database to start a session.</p>
            <p class="buttons"><a class="button" href="/admin">Try again</a></p>
            """),
        StatusCodes.Status503ServiceUnavailable);

    public static PageContent SignedOut { get; } = new(
        "Signed out",
        Html.Of($"""
            <p>Your session here has ended. You may still be signed in to your organization in this browser.</p>
            <p class="buttons"><a class="button" href="/admin">Sign in again</a> <a class="button" href="/admin/sign-in?another">Use another account</a></p>
            """));

    public const string StartingMessage = "Portaqor is still starting. Try again in a moment.";

    public static PageContent Starting { get; } = Away(StartingMessage);

    private const string OfflineMessage = "Portaqor could not reach the database or Dataverse. Try again in a moment.";

    public static PageContent Unavailable { get; } = Away(OfflineMessage);

    /// <summary>The same for somebody with a session, who must be able to end it.</summary>
    public static PageContent UnavailableSignedIn { get; } = Away(OfflineMessage, Html.Of($"""
        <button type="button" disabled data-post="/admin/api/sign-out">Sign out</button>
        <noscript>Enable JavaScript to sign out.</noscript>
        """));

    public static PageContent Restricted { get; } = new(
        "Page unavailable",
        Html.Of($"""<p>Your role does not have access to this page.</p>"""),
        StatusCodes.Status403Forbidden);

    public static PageContent NotFound { get; } = new(
        "Not found",
        Html.Of($"""
            <p>Check the address or search by reference number. Older jobs, deliveries and log entries may have expired.</p>
            <p class="buttons"><a class="button primary" href="/admin/reference">Find a reference</a> <a class="button" href="/admin">Back to overview</a></p>
            """),
        StatusCodes.Status404NotFound);

    private static PageContent Away(string message, Html more = default) => new(
        "Not available right now",
        Html.Of($"""
            <p>{message}</p>
            <p class="buttons"><a class="button" href="">Try again</a>{more}</p>
            """),
        StatusCodes.Status503ServiceUnavailable);

    public static PageContent SignInFailed(string? reference) => new(
        "Sign-in failed",
        Html.Of($"""
            <p>Check that your browser allows cookies and try again. Each sign-in attempt expires after 15 minutes.</p>
            {Html.If(reference is not null, () => Html.Of($"""<p>If sign-in fails again, give your administrator the reference number <strong class="code">{reference}</strong>.</p>"""))}
            <p class="buttons"><a class="button" href="/admin">Try again</a></p>
            """),
        StatusCodes.Status400BadRequest);

    public static PageContent Failed(string reference) => new(
        "Page unavailable",
        Html.Of($"""
            <p>Portaqor could not load this page. If the problem continues, give your administrator reference <strong class="code">{reference}</strong>.</p>
            <p class="buttons"><a class="button" href="">Try again</a> <a class="button" href="/admin">Back to overview</a></p>
            """),
        StatusCodes.Status500InternalServerError);
}
