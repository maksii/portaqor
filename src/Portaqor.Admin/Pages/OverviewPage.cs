using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Admin.Pages;

/// <summary>The live view and its supporting tables share one snapshot and one filter.</summary>
internal sealed class OverviewPage(
    DashboardData dashboard, SiteRegistry sites, PortaqorSettings settings, Notices notices, IInstance instance) : StaffPage
{
    private static readonly Html Updates = Html.Of(
        $"""
        <div id="updates" hidden>
        <span id="update-state" role="status"></span>
        <button id="pause-updates" type="button">{StaffView.Icon("M8 5v14M16 5v14")}{StaffView.Icon("M6 4l13 8-13 8z")}<span>Pause updates</span></button>
        <button id="refresh" type="button" aria-label="Refresh now" title="Refresh now">{StaffView.Icon("M20 5v6h-6M20 11a8 8 0 1 0-2 7")}</button>
        <a id="sign-in-again" href="/admin" hidden>Sign in again</a>
        </div>
        """);

    public override string Path => "";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var environment = request.Query("environment");
        var site = request.Query("site");
        if ((environment is not null && sites.FindEnvironment(environment) is null)
            || (site is not null && (sites.Find(site) is not { } target || (environment is not null && target.Environment.Name != environment))))
        {
            return new PageContent("Overview", Html.Of($"""
                <p class="note warn">This environment and site selection is unavailable. <a href="/admin">Show all sites</a></p>
                """), StatusCodes.Status400BadRequest);
        }

        var data = await dashboard.ReadAsync(environment, site, cancellationToken);
        var instances = data.Instances;
        var (found, unused) = (notices.Current, notices.Unused);
        var everywhere = data.Reporting > 1 ? $"{data.Reporting} instances" : "this instance";
        var source = instances.FirstOrDefault(row => row.Id("id") == instance.Id)?.Text("name") ?? Environment.MachineName;
        var signals = data.Signals.OrderByDescending(signal => signal.Critical).ToList();
        string Link(string path, string? state = null) => Parts.Link(path, ("state", state), ("environment", environment), ("site", site));

        var problems = Link("/admin/problems");
        return new PageContent("Overview", Html.Of(
            $"""
            {Scope(environment, site)}
            <div id="dashboard" data-confirmed="{(request.Staff.IsConfirmed ? "yes" : "no")}" data-environment="{environment}" data-site="{site}">
            {Summary(data.At, environment, site, signals, found.Count)}
            <section aria-labelledby="now"><h2 class="visually-hidden" id="now">Current activity</h2>
            <dl class="tiles">
            {Tile("Active contacts", "contacts", data.Contacts, $"Signed in on {everywhere}", "M16 20v-1a6 6 0 0 0-12 0v1M14 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0M17 4q6 4 0 7m1 3q4 1 4 6")}
            {Tile("Live connections", "streams", data.Streams, $"Open on {everywhere}", "M8 7a7 7 0 0 0 0 10M16 7a7 7 0 0 1 0 10M5 4a11 11 0 0 0 0 16M19 4a11 11 0 0 1 0 16M14 12a2 2 0 1 1-4 0 2 2 0 1 1 4 0")}
            {Tile("Running jobs", "running", data.Running, FormattableString.Invariant($"{data.RunningWebhooks:N0} via webhook"), "M3 5h18v14H3zM8 5V3h8v2M3 10h18M10 10v3h4v-3", Link("/admin/jobs", "running"))}
            {Tile("Queued jobs", "queued", data.Queued, FormattableString.Invariant($"{data.Ready:N0} ready · {data.QueuedWebhooks:N0} webhooks"), "M4 5h16M4 12h16M4 19h9", Link("/admin/jobs", "queued"))}
            </dl></section>
            <div class="panels">
            {DashboardPanels.Flow(data, data.Reporting > 1 ? everywhere : source)}
            {Connections(data, source)}
            </div>
            {Guidance(signals, problems)}
            {NoticeList(found, unused)}
            <div class="panels">
            {DashboardPanels.Trend(data.Activity, problems)}
            {DashboardPanels.Capacity(data)}
            </div>
            <dl class="tiles supporting">
            {Detail("Active instances", Html.Of($"{instances.Count(row => row.Is("alive"))}"), "#instances")}
            {Detail("Awaiting input", Html.Of($"{data.Waiting}"), Link("/admin/jobs", "waiting"))}
            {Detail("Longest queue wait", Html.Of($"{(data.OldestReady is { } wait ? Parts.Duration(wait) : "None")}"), "#queue")}
            {Detail("Database size", Html.Of($"{Parts.Size(data.Space.Number("database_bytes")!.Value)}"))}
            </dl>
            {Instances(data)}
            {QueueAndRefusals(data)}
            </div>
            """), Tools: Updates);
    }

    private Html Summary(DateTimeOffset at, string? environment, string? site, List<DashboardSignal> signals, int noticeCount)
    {
        var critical = signals.Any(signal => signal.Critical);
        var warning = signals.Count > 0 || noticeCount > 0 || settings.Paused;
        var status = critical ? "Action needed" : warning ? "Needs review" : "No issues detected";
        var tone = critical ? "bad" : warning ? "warn" : "good";
        return Html.Of(
            $"""
            <div class="summary">
            <a href="{(signals.Count > 0 ? "#guidance" : noticeCount > 0 ? "#notices" : "#connections")}" class="state {tone}">{StaffView.Icon(warning ? "M12 3 22 20H2zM12 9v4m0 3v.5" : "M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M8 12l3 3 6-6")}{status}</a>
            <strong><bdi>{environment ?? "All environments"}</bdi> / <bdi>{site ?? "All sites"}</bdi></strong>
            <span class="short-time">Updated {Parts.Time(at.UtcDateTime)}</span>
            </div>
            {(settings.Paused ? Parts.Paused : default)}
            """);
    }

    private static Html Connections(DashboardSnapshot data, string source) => Html.Of(
        $"""
        <section aria-labelledby="connections" class="panel">
        <h2 id="connections">Connections</h2>
        <dl class="checks">
        {Html.Join(data.Dependencies, connection => Html.Of($"""<div><dt>{Title(connection.Key)}</dt><dd>{Parts.State(connection.Value ? "available" : "unavailable")}</dd></div>"""))}
        {Html.Join(data.Services, service => Html.Of($"""
            <div><dt>{service.Name}</dt><dd>{(service.Calls == 0 ? Html.Of($"""<span class="state quiet">Not called</span>""") : Parts.State(service.IsFailing ? "unavailable" : "available"))}
            {Html.If(service.Calls > 0, () => Html.Of($"""<div class="source">{service.Failures} of {service.Calls} {(service.Calls == 1 ? "call" : "calls")} failed · {Parts.Duration(TimeSpan.FromMilliseconds(service.AverageMs!.Value))} average{Html.If(service.LastFailure is not null, () => Html.Of($" · last failure {Parts.Time(service.LastFailure!.Value.UtcDateTime)}"))}</div>"""))}</dd></div>
            """))}
        <div><dt><a href="/admin/webhooks#receivers">Paused receivers</a></dt><dd>{data.PausedReceivers}</dd></div>
        <div><dt>Failing receivers</dt><dd>{data.FailingReceivers}</dd></div>
        </dl>
        <p class="source">Checks run on <bdi>{source}</bdi> across all environments. {Html.If(data.Services.Count > 0, () => Html.Of($"Named services show their calls of the last 15 minutes on every instance. "))}<a href="#instances">Compare instances</a></p>
        </section>
        """);

    private static Html Guidance(List<DashboardSignal> signals, string problems) => signals.Count == 0 ? default : Html.Of(
        $"""
        <section aria-labelledby="guidance" class="panel guidance"><h2 id="guidance">What to check</h2>
        <ul>{Html.Join(signals, signal => Html.Of($"""
            <li><a href="{(signal.Link == "/admin/problems" ? problems : signal.Link)}" class="{(signal.Critical ? "critical" : "review")}">{signal.Title}</a>
            <span>{signal.Advice}</span></li>
            """))}</ul></section>
        """);

    private static Html NoticeList(IReadOnlyList<(string Source, string Text)> found, IReadOnlyList<(string Source, string Text)> unused) => Html.Of(
        $"""
        <section aria-labelledby="notices" class="notice-list{(found.Count == 0 ? " quiet" : "")}"><h2 id="notices">Notices</h2>
        {(found.Count == 0
            ? Html.Of($"""<p class="hint">No notices from this instance.</p>""")
            : Html.Of($"""<ul class="notices">{Html.Join(found, notice => Html.Of($"""<li><span class="source">{notice.Source}</span> {notice.Text}</li>"""))}</ul><p class="hint">These notices apply to the instance serving this page.</p>"""))}
        {Html.If(unused.Count > 0, () => Html.Of(
            $"""
            <details id="unused"><summary>{unused.Count} {(unused.Count == 1 ? "notice" : "notices")} about tables that no registration uses</summary>
            <ul class="notices">{Html.Join(unused, notice => Html.Of($"""<li><span class="source">{notice.Source}</span> {notice.Text}</li>"""))}</ul></details>
            """))}
        </section>
        """);

    private Html Instances(DashboardSnapshot data) => Html.Of(
        $"""
        <section aria-labelledby="instances"><h2 id="instances">Instances</h2>
        <p class="hint">Requests cover up to 30 minutes for the selected sites. The other instances report every 15 seconds. A contact with pages on two instances counts on both.</p>
        {Parts.Table("Processes of this service", data.Instances, "No instance has reported yet.",
            new("Name", row => Html.Of($"""{row.Text("name")} <span class="source code" title="{row.Id("id")!.Value}">{DashboardSignal.ShortId(row)}</span>{Html.If(row.Id("id") == instance.Id, () => Html.Of($""" <span class="source">serving this page</span>"""))}""")),
            new("State", row => row.Is("alive") ? Html.Of($"""<span class="state good">Running</span>""") : row.Time("stopped_at") is not null ? Html.Of($"""<span class="state quiet">Stopped</span>""") : Html.Of($"""<span class="state bad">Lost</span>""")),
            new("Version", row => Html.Of($"""{Html.If(row.Text("host_version") is not null, () => Html.Of($"""<div>{Version(row.Text("host_version")!)}</div>"""))}<div class="source">Portaqor {Version(row.Text("version")!)}</div>""")),
            new("Tasks", row => Html.Of($"{string.Join(", ", row.Texts("roles").Select(role => role == "Api" ? "API" : role))}")),
            new("Jobs", row => Html.Of($"{row.Number("running")!.Value} of {row.Number("job_slots")!.Value}"), "number"),
            new("Activity", row => data.Shares.TryGetValue(row.Id("id")!.Value, out var share) ? Share(share, row.Is("alive")) : Parts.None, "share"),
            new("Connections and limits", row => Html.If(row.Is("alive"), () => Usage(row.Json("health"))), "wide health"),
            new("Started", row => Parts.Time(row.Time("started_at"))),
            new("Last seen", row => Parts.Time(row.Time("seen_at"))))}
        </section>
        """);

    private Html QueueAndRefusals(DashboardSnapshot data)
    {
        var (queue, nobody, refusals) = (data.Queue, data.Unsupported, data.Refusals);
        return Html.Of(
            $"""
            <section aria-labelledby="queue"><h2 id="queue">Queue</h2>
            {Html.If(nobody.Count > 0, () => Html.Of($"""
                <p class="note warn">No active instance supports these job versions. If an upgrade just finished, check the deployed versions.</p>
                {Parts.Table("Jobs that no instance can run", nobody, "",
                    new("Type", row => Html.Of($"{row.Text("job_type")}, version {row.Number("job_version")!.Value}")),
                    new("Jobs", row => Parts.Number(row.Number("jobs")), "number"),
                    new("Oldest", row => Parts.Time(row.Time("oldest"))),
                    new("Site", row => Parts.Site(row, sites)))}
                """))}
            {Parts.Table("Queued jobs by type", queue, "The queue is empty.",
                new("Type", row => Html.Of($"""<a href="{Parts.Link("/admin/jobs", ("state", "queued"), ("type", row.Text("job_type")), ("site", row.Text("site")), ("environment", row.Text("environment")))}">{row.Text("job_type")}</a>""")),
                new("Queued", row => Parts.Number(row.Number("queued")), "number"),
                new("Ready now", row => Parts.Number(row.Number("ready")), "number"),
                new("Longest wait", row => row.Duration("oldest_ready") is { } time ? Html.Of($"{Parts.Duration(time)}") : Parts.None, "number"),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            <section aria-labelledby="refused"><h2 id="refused">Refused requests</h2>
            <p class="hint">Requests refused before sign-in and rejected incoming events during the current UTC hour and the previous 23 hours, busiest first.{Html.If(data.RefusalGroups > refusals.Count, () => Html.Of($" Showing {refusals.Count} of {data.RefusalGroups} groups."))}</p>
            {Parts.Table("Calls that were refused before Portaqor knew who asked, and incoming events that were not taken", refusals, "No requests were refused.",
                new("Reason", row => Html.Of($"{Parts.Words(row.Text("reason")!)}")),
                new("Calls", row => Parts.Number(row.Number("calls")), "number"),
                new("Latest hour", row => Parts.Time(row.Time("last_hour"))),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            """);
    }

    private Html Scope(string? environment, string? site) =>
        Html.If(sites.Environments.Count > 1 || sites.Sites.Count > 1 || environment is not null || site is not null, () => Html.Of(
            $"""
            <form class="filters scope" method="get" action="/admin" aria-label="Filter activity">
            {Html.If(sites.Environments.Count > 1 || environment is not null, () => Fields.Choice("environment", "Environment", environment, [("", "All environments"), .. sites.Environments.Select(item => (item.Name, item.Name))]))}
            {Fields.Choice("site", "Site", site, [("", "All sites"), .. sites.Sites.Select(item => (item.Name, item.Name))])}
            <div class="buttons"><button type="submit">Apply filters</button>{Html.If(environment is not null || site is not null, () => Html.Of($"""<a class="button" href="/admin">Clear filters</a>"""))}</div>
            </form>
            """));

    private static Html Tile(string name, string id, long? number, string detail, string icon, string? address = null) => Html.Of(
        $"""
        <div><dt>{StaffView.Icon(icon)}{(address is null ? Html.Of($"{name}") : Html.Of($"""<a href="{address}">{name}</a>"""))}</dt>
        <dd id="{id}"{Html.If(number is null, () => Html.Of($""" class="absent" """))}>{(number is null ? Html.Of($"Unavailable") : Parts.Number(number))}</dd><dd class="source">{detail}</dd></div>
        """);

    private static Html Detail(string name, Html value, string? address = null) => Html.Of(
        $"""<div><dt>{(address is null ? Html.Of($"{name}") : Html.Of($"""<a href="{address}">{name}</a>"""))}</dt><dd>{value}</dd></div>""");

    private static Html Share(InstanceShare share, bool isAlive) => Html.Of(
        $"""
        {Html.If(isAlive && share.Streams is not null, () => Html.Of($"""<div class="fact">{share.Streams!.Value} connections · {share.Contacts!.Value} contacts</div>"""))}
        <div class="fact">{share.Requests} requests · {share.Errors} server errors</div>
        """);

    /// <summary>Instances of one release can come from different builds. The beginning of the commit is enough to see it.</summary>
    private static Html Version(string version) => version.Split('+', 2) is [var release, { Length: > 8 } build]
        ? Html.Of($"""{release}<div class="source code">{build[..8]}</div>""") : Html.Of($"{version}");

    private static string Title(string dependency) => dependency switch { "postgresql" => "PostgreSQL", "dataverse" => "Dataverse", "staff-sign-in" => "Staff sign-in", _ => Parts.Words(dependency) };

    /// <summary>
    /// What Storage wrote for an instance: numbers by dependency, and <c>available</c> as 0 or 1. A name such as <c>dataverse.main.jobs.running</c>
    /// names the dependency, environment, workload and metric. Keep each group together.
    /// </summary>
    private static Html Usage(JsonElement? health) => health is not { ValueKind: JsonValueKind.Object } json ? Parts.None : Html.Join(
        json.EnumerateObject().Where(dependency => dependency.Value.ValueKind is JsonValueKind.Object),
        dependency => Html.Of(
            $"""
            <div class="service"><div class="service-state"><strong>{Title(dependency.Name)}</strong> {Html.If(dependency.Value.TryGetProperty("available", out var available), () => Parts.State(available.TryGetInt64(out var yes) && yes == 1 ? "available" : "unavailable"))}</div>
            {Html.Join(
                dependency.Value.EnumerateObject().Where(number => number.Name != "available" && number.Value.TryGetInt64(out _))
                    .Select(number => (Path: number.Name.Split('.'), Value: number.Value.GetInt64()))
                    .GroupBy(number => string.Join(", ", number.Path.SkipLast(1).SkipWhile(part => part == dependency.Name)), StringComparer.Ordinal),
                group => Html.Of($"""
                    <div class="limits">
                    {Html.If(group.Key.Length > 0, () => Html.Of($"""<strong>{group.Key}</strong>"""))}
                    {Html.Join(group, number => Html.Of($"""<span class="pair">{Parts.Words(number.Path[^1])} <b>{number.Value}</b></span>"""))}
                    </div>
                    """))}
            </div>
            """));
}
