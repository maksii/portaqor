using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Admin.Pages;

/// <summary>Is everything all right? What needs repair stands first.</summary>
internal sealed class OverviewPage(
    AdminQueries queries, SiteRegistry sites, PortaqorSettings settings, Notices notices, IInstance instance, DependencyStates dependencies) : StaffPage
{
    public override string Path => "";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var connections = dependencies.AskAsync();
        var results = await queries.OverviewAsync(cancellationToken);
        var (instances, queue, nobody, active, refusals) = (results[0], results[1], results[2], results[3], results[5]);
        var space = results[4][0];
        var oldest = queue.Select(row => row.Duration("oldest_ready")).Max();
        var found = notices.Current;
        var states = await connections;
        return new PageContent("Overview", Html.Of(
            $"""
            {Html.If(settings.Paused, () => Html.Of($"""<p class="note warn">Jobs, schedules and outgoing webhooks are paused after a restore. To resume them, run <span class="code">work release</span>.</p>"""))}
            <section aria-labelledby="notices"><h2 id="notices">Notices</h2>
            {(found.Count == 0
                ? Html.Of($"""<p class="empty">No notices from this instance.</p>""")
                : Html.Of($"""<ul class="notices">{Html.Join(found, notice => Html.Of($"""<li><span class="source">{notice.Source}</span> {notice.Text}</li>"""))}</ul><p class="hint">These notices apply to the instance serving this page.</p>"""))}
            </section>
            <section aria-labelledby="now"><h2 id="now">Current activity</h2>
            <dl class="tiles">
            {Tile("Active instances", Html.Of($"{instances.Count(row => row.Is("alive"))}"), "#instances")}
            {Tile("Running jobs", Jobs("running", active), "/admin/jobs?state=running")}
            {Tile("Queued jobs", Html.Of($"{queue.Sum(row => row.Number("queued")!.Value)}"), "/admin/jobs?state=queued")}
            {Tile("Longest queue wait", Html.Of($"{(oldest is { } wait ? Parts.Duration(wait) : "None")}"))}
            {Tile("Awaiting input", Jobs("waiting", active), "/admin/jobs?state=waiting")}
            {Tile("Paused receivers", Parts.Number(space.Number("endpoints_paused")), "/admin/webhooks#receivers")}
            {Tile("Temporary files", Html.Of($"{space.Number("file_slots_used")!.Value} of {space.Number("file_slots")!.Value}"), "/admin/temporary")}
            {Tile("Database size", Html.Of($"{Parts.Size(space.Number("database_bytes")!.Value)}"))}
            </dl></section>
            <section aria-labelledby="connections"><h2 id="connections">Connections</h2>
            <dl class="tiles">{Html.Join(states, connection => Tile(Title(connection.Key), Parts.State(connection.Value ? "available" : "unavailable")))}</dl>
            <p class="hint">These checks ran on the instance serving this page. See <a href="#instances">all instances</a> for individual limits.</p>
            </section>
            <section aria-labelledby="instances"><h2 id="instances">Instances</h2>
            {Parts.Table("Processes of this service", instances, "No instance has reported yet.",
                new("Name", row => Html.Of($"""{row.Text("name")}{Html.If(row.Id("id") == instance.Id, () => Html.Of($""" <span class="source">serving this page</span>"""))}""")),
                new("State", row => row.Is("alive") ? Html.Of($"""<span class="state good">Running</span>""") : row.Time("stopped_at") is not null ? Html.Of($"""<span class="state quiet">Stopped</span>""") : Html.Of($"""<span class="state bad">Lost</span>""")),
                new("Version", row => Version(row.Text("version")!)),
                new("Tasks", row => Html.Of($"{string.Join(", ", row.Texts("roles").Select(role => role == "Api" ? "API" : role))}")),
                new("Jobs", row => Html.Of($"{row.Number("running")!.Value} of {row.Number("job_slots")!.Value}"), "number"),
                new("Connections and limits", row => Html.If(row.Is("alive"), () => Usage(row.Json("health"))), "wide health"),
                new("Started", row => Parts.Time(row.Time("started_at"))),
                new("Last seen", row => Parts.Time(row.Time("seen_at"))))}
            </section>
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
            <p class="hint">Requests refused before sign-in and rejected incoming events in the last 24 hours.</p>
            {Parts.Table("Calls that were refused before Portaqor knew who asked, and incoming events that were not taken", refusals, "No requests were refused.",
                new("Reason", row => Html.Of($"{Parts.Words(row.Text("reason")!)}")),
                new("Calls", row => Parts.Number(row.Number("calls")), "number"),
                new("Latest hour", row => Parts.Time(row.Time("last_hour"))),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            """));
    }

    private static Html Jobs(string state, IReadOnlyList<AdminRow> active) =>
        Html.Of($"{active.Where(row => row.Text("state") == state).Sum(row => row.Number("jobs")!.Value)}");

    private static Html Tile(string name, Html value, string? address = null) => Html.Of(
        $"""<div><dt>{(address is null ? Html.Of($"{name}") : Html.Of($"""<a href="{address}">{name}</a>"""))}</dt><dd>{value}</dd></div>""");

    /// <summary>Instances of one release can come from different builds. The beginning of the commit is enough to see it.</summary>
    private static Html Version(string version) => version.Split('+', 2) is [var release, { Length: > 8 } build]
        ? Html.Of($"""{release}<div class="source code">{build[..8]}</div>""") : Html.Of($"{version}");

    private static string Title(string dependency) => dependency switch { "postgresql" => "PostgreSQL", "dataverse" => "Dataverse", _ => Parts.Words(dependency) };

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
