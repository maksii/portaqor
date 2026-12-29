using System.Globalization;

namespace Portaqor.Admin.Pages;

/// <summary>Text, counts and scales are present even without script, animation or colour.</summary>
internal static class DashboardPanels
{
    public static Html Flow(DashboardSnapshot data, string source)
    {
        var activity = data.Activity;
        var requests = activity.Sum(row => row.Requests);
        var dataverse = activity.Sum(row => row.Dataverse);
        var database = activity.Sum(row => row.Database);
        var services = activity.Sum(row => row.Services);
        var errors = activity.Sum(row => row.Errors);
        var last = activity[^1];
        return Html.Of(
            $"""
            <section aria-labelledby="flow" class="panel flow">
            <div class="panel-title"><h2 id="flow">Activity flow</h2>
            <span class="short-time">Since {Parts.Time(activity[0].Start.UtcDateTime)} · <bdi>{source}</bdi></span></div>
            <div class="flow-map">
            <svg aria-hidden="true" viewBox="0 0 400 180" preserveAspectRatio="none">
            {Lane("M0 90H190", last.Requests)}
            {Lane("M210 90C310 90 300 30 360 30H400", last.Dataverse)}
            {Lane("M210 90H400", last.Database)}
            {Lane("M210 90C310 90 300 150 360 150H400", last.Services)}
            </svg>
            <div class="incoming"><span>Portal requests</span><strong id="requests-total">{requests}</strong>
            <span class="{(errors > 0 ? "failure" : "")}">{errors} server {(errors == 1 ? "error" : "errors")}</span></div>
            <div class="hub"><span>Portaqor</span></div>
            <div class="targets">
            {Target("Dataverse", dataverse, "M12 2l10 5v10l-10 5-10-5V7zM2 7l10 5 10-5M12 12v10M7 5l10 5v5")}
            {Target("PostgreSQL", database, "M21 6a9 4 0 1 1-18 0 9 4 0 1 1 18 0v12a9 4 0 0 1-18 0V6M3 12a9 4 0 0 0 18 0")}
            {Target("Services", services, "M10 6 4 12l6 6M14 6l6 6-6 6")}
            </div>
            </div>
            <p>Branches count requests with measured time outside authorization. A request can use several branches. Highlights show traffic this minute.</p>
            </section>
            """);
    }

    private static Html Lane(string path, long recent) => Html.Of(
        $"""
        <path d="{path}" pathLength="100"/>
        {Html.If(recent > 0, () => Html.Of($"""<path class="traffic" d="{path}" pathLength="100"/>"""))}
        """);

    private static Html Target(string label, long value, string icon) => Html.Of(
        $"""<div>{StaffView.Icon(icon)}<span>{label}</span><strong>{value}</strong></div>""");

    public static Html Trend(IReadOnlyList<ActivityMinute> activity, string problems)
    {
        var requests = activity.Sum(row => row.Requests);
        var errors = activity.Sum(row => row.Errors);
        var rejected = activity.Sum(row => row.Rejected);
        var peak = activity.Max(row => row.Requests);
        var average = requests == 0 ? null : activity.Sum(row => row.AverageMs * row.Requests) / requests;
        return Html.Of(
            $"""
            <section aria-labelledby="history" class="panel history">
            <div class="panel-title"><h2 id="history">Request history</h2><a href="{problems}">View problems</a></div>
            <div class="legend"><span>&lt;400 <b>{requests - rejected - errors}</b></span><span>4xx <b>{rejected}</b></span><span>5xx <b>{errors}</b></span></div>
            <div class="plot" aria-hidden="true">
            {(peak == 0 ? Html.Of($"""<span>No completed portal requests</span>""") : Html.Join(activity, row => Bar(row, peak)))}
            </div>
            <div class="axis short-time">{Parts.Time(activity[0].Start.UtcDateTime)}<span>Peak {peak}/min</span><span>Now</span></div>
            <p class="source">Average response <b>{Latency(average)}</b> · Job attempts <b>{activity.Sum(row => row.Attempts)}</b></p>
            <details><summary>Minute breakdown</summary>
            <p class="source">Up to 30 minutes on all instances. The first and last may be partial. Streams, pre-sign-in refusals, disconnections and job attempts are excluded from request totals.</p>
            <ol>{Html.Join(activity.Reverse(), row => Html.Of(
                $"""
                <li><span class="short-time">{Parts.Time(row.Start.UtcDateTime)}</span>
                <span>{row.Requests} requests · {row.Rejected} 4xx · {row.Errors} 5xx · {Latency(row.AverageMs)} average · {row.Attempts} job attempts</span></li>
                """))}</ol>
            </details>
            </section>
            """);
    }

    private static string Latency(double? average) => average is { } ms ? Parts.Duration(TimeSpan.FromMilliseconds(ms)) : "—";

    private static Html Bar(ActivityMinute minute, long peak)
    {
        // Cumulative boundaries avoid rounding a stack past the top of the scale.
        string Boundary(long count) => (100 - (100.0 * count / peak)).ToString("0.###", CultureInfo.InvariantCulture);
        var top = Boundary(minute.Requests);
        var middle = Boundary(minute.Requests - minute.Errors);
        var bottom = Boundary(minute.Requests - minute.Errors - minute.Rejected);
        return Html.Of(
            $"""
            <svg viewBox="0 0 10 100" preserveAspectRatio="none">
            <title>{Parts.Utc(minute.Start.UtcDateTime)} · {minute.Requests} requests · {minute.Rejected} 4xx · {minute.Errors} 5xx</title>
            <path d="M0 100V{bottom}H10V100Z"/><path d="M0 {bottom}V{middle}H10V{bottom}Z"/><path d="M0 {middle}V{top}H10V{middle}Z"/>
            </svg>
            """);
    }

    public static Html Capacity(DashboardSnapshot data) => Html.Of(
        $"""
        <section aria-labelledby="capacity" class="panel capacity">
        <h2 id="capacity">Capacity</h2>
        <dl>
        {Meter("Worker slots", "#instances", data.OccupiedSlots, data.JobSlots)}
        {Meter(data.Reporting > 1 ? "Live streams, fullest instance" : "Live streams", "#instances", data.Fullest?.Total, data.Fullest?.Limit ?? 0)}
        {Meter("Temporary files", "/admin/temporary", data.Space.Number("file_slots_used"), data.Space.Number("file_slots")!.Value)}
        </dl>
        <p class="source">All sites. Worker slots and file slots are shared across instances.</p>
        </section>
        """);

    private static Html Meter(string name, string? link, long? used, long limit) => Html.Of(
        $"""
        <div><dt>{(link is null ? Html.Of($"{name}") : Html.Of($"""<a href="{link}">{name}</a>"""))}</dt>
        <dd>{(used is { } count ? Html.Of($"{count} of {limit}") : Html.Of($"Unavailable"))}</dd>
        {Html.If(used is not null && limit > 0, () => Html.Of(
            $"""<dd class="track"><progress aria-label="{name}" max="{limit.ToString(CultureInfo.InvariantCulture)}" value="{used!.Value.ToString(CultureInfo.InvariantCulture)}"></progress></dd>"""))}
        </div>
        """);
}
