using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>Messages to other systems, and receivers that do not take them.</summary>
internal sealed class WebhooksPage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings) : StaffPage
{
    private static readonly string[] States = ["queued", "running", "succeeded", "failed", "cancelled"];

    public override string Path => "/webhooks";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = List(request, "/admin/webhooks#all");
        var deliveries = list.IsWrong ? new ListPage([], false) : await queries.DeliveriesAsync(list.Filter, cancellationToken);
        var now = await queries.WaitingDeliveriesAsync(cancellationToken);
        var (waiting, receivers) = (now[0], now[1]);
        return new PageContent("Webhooks", Html.Of(
            $"""
            <nav class="jump deliveries" aria-label="On this page">
            <a href="#receivers">Failing or paused <b>{receivers.Count}</b></a>
            <a href="#waiting">Pending <b>{(waiting is [var first, ..] ? first.Number("total")!.Value : 0)}</b></a>
            <a href="#all">All messages</a>
            </nav>
            <section aria-labelledby="receivers"><h2 id="receivers">Failing and paused receivers</h2>
            {Parts.Table("Receivers that failed lately", receivers, "No receivers are failing or paused.", [
                new("Receiver", row => Parts.Named(Parts.Text(row.Text("name")), row, sites)),
                new("State", row => row.Time("paused_at") is null ? Html.Of($"""<span class="state warn">Failing</span>""") : Html.Of($"""<span class="state bad">Paused</span> since {Parts.Time(row.Time("paused_at"))}""")),
                new("Consecutive failures", row => Parts.Number(row.Number("failures")), "number"),
                new("Failing since", row => Parts.Time(row.Time("failing_since"))),
                .. (request.CanStop("webhook.pause") || request.CanChange("webhook.resume")) ? [new Column("Action", row => Change(row, request))] : Array.Empty<Column>()])}
            {Html.If(request.CanStop("webhook.pause"), () => Others(receivers))}
            </section>
            <section aria-labelledby="waiting"><h2 id="waiting">Pending deliveries</h2>
            {Parts.Cut(waiting, "messages", "oldest")}
            {Parts.Table("Messages that are not sent yet, at most 20", waiting, "No messages are waiting for delivery.",
                new("Message", row => Parts.Job(row.Id("job_id"), Parts.Text(row.Text("event_type")))),
                new("Receiver", row => Parts.Text(row.Text("endpoint"))),
                new("State", row => Parts.State(row.Text("state"))),
                new("Created", row => Parts.Time(row.Time("created_at"))),
                new("Next attempt", row => Parts.Eligible(row, "next_try_at", settings.Paused)),
                new("Attempts", row => Parts.Number(row.Number("tries")), "number"),
                new("Last response", Answer),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            <section aria-labelledby="all"><h2 id="all">All messages</h2>
            {list.Results(() => Html.Of($"{Table(deliveries.Rows, sites, request, settings.Paused)}{list.Pages(deliveries, "id")}"))}
            </section>
            """));
    }

    internal ListRequest List(PageRequest request, string path) => new ListRequest(request, path, "receiver", "message").Sites(sites)
        .Kind("Receiver", settings.WebhookEndpoints.Keys.Order(StringComparer.Ordinal), inWords: false).State("State", States)
        .Name("Message", settings.WebhookEndpoints.Values.SelectMany(endpoint => endpoint.Types).Distinct().Order(StringComparer.Ordinal)).Contact().Reference();

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, PageRequest request, bool paused) => Parts.Table(
        "Messages to other systems",
        rows,
        "No messages match.",
        [
            new("Message", row => Parts.Named(row.Text("state") is null ? Parts.Text(row.Text("event_type")) : Parts.Job(row.Id("job_id"), Parts.Text(row.Text("event_type"))), row, sites)),
            new("Receiver", row => Parts.Text(row.Text("endpoint"))),
            new("State", row => Html.Of($"""{Parts.State(row.Text("delivery_state"))}{Html.If(row.Text("state") is null, () => Html.Of($"""<div class="source">Job expired</div>"""))}""")),
            new("Created", row => Parts.Time(row.Time("created_at"))),
            new("Last response", row => Html.Of(
                $"""{Answer(row)}{Html.If(row.Time("last_try_at") is not null, () => Html.Of($"""<div class="source">Attempt {row.Number("tries")!.Value}, {Parts.Time(row.Time("last_try_at"))}</div>"""))}""")),
            new("Content", row => Parts.Hidden(row.Number("body_bytes")) ?? Parts.None),
            new("Contact", row => Parts.Contact(row.Id("contact_id"), "/admin/webhooks#all")),
            new("Reference", row => Parts.Reference(row.Text("reference"))),
            new("Message ID", row => Html.Of($"""<span class="code id" tabindex="0" title="{row.Id("id")!.Value}">{row.Id("id")!.Value}</span>""")),
            .. request.CanChange("webhook.send_again") ? [new Column("Action", row => SendAgain(row, paused))] : Array.Empty<Column>(),
        ]);

    internal static Html Answer(AdminRow row) => Html.Of(
        $"""{Html.If(row.Number("last_status") is not null, () => Html.Of($"""<span class="code">{row.Number("last_status")!.Value}</span> """))}{(row.Text("last_error") is { } error ? Html.Of($"{error}") : row.Number("last_status") is null ? Parts.None : default)}""");

    // Many messages have the same type and receiver. A receiver looks at the ID, so people can compare it there.
    private static Html SendAgain(AdminRow row, bool paused) => row.Text("state") is "queued" or "running" ? Html.Of($"""<span class="none">In progress</span>""") : Parts.Button(
        "Send again", $"/admin/api/deliveries/{row.Id("id")!.Value:D}/send",
        $"Queue {Name(row)} again? It was created {Parts.Utc(row.Time("created_at")!.Value)}. The message keeps its ID. A receiver that does not check IDs may process it twice.{(paused ? " " + Parts.HeldText : "")}",
        "Confirm resend", "danger", label: $"Send again: {Name(row)}");

    private static string Name(AdminRow row) =>
        $"{row.Text("event_type")} to {row.Text("endpoint")} for {row.Text("environment")}/{row.Text("site")}, {(row.Text("reference") is { } reference ? $"reference {reference}, " : "")}message ID {row.Id("id")!.Value:D}";

    private Html Change(AdminRow row, PageRequest request)
    {
        var (environment, site, name) = (row.Text("environment")!, row.Text("site")!, row.Text("name")!);
        if (sites.Find(site)?.Environment.Name != environment) return Html.Of($"Site not configured in this environment");
        return row.Time("paused_at") is null
            ? Html.If(request.CanStop("webhook.pause"), () => Pause(environment, site, name))
            : Html.If(request.CanChange("webhook.resume"), () => Parts.Button(
            "Resume", $"/admin/api/endpoints/{Uri.EscapeDataString(site)}/{Uri.EscapeDataString(name)}/resume",
            $"Resume deliveries to {name} for {site} in {environment}? All queued messages for this receiver become eligible for delivery immediately.{(settings.Paused ? " The service is paused, so only released messages are sent." : "")}",
            "Confirm resume", "primary", $"Resume {name} for {site} in {environment}", environment: environment));
    }

    private static Html Pause(string environment, string site, string name) => Parts.Button(
        "Pause", $"/admin/api/endpoints/{Uri.EscapeDataString(site)}/{Uri.EscapeDataString(name)}/pause",
        $"Hold messages to {name} for {site} in {environment}? They wait until somebody resumes the receiver. Messages older than the delivery limit for this receiver (three days by default) fail and need a manual resend.",
        "Confirm pause", "danger", $"Pause {name} for {site} in {environment}", environment: environment);

    /// <summary>A receiver without a failure is not in the table above, but its owner can ask for a pause, for example during maintenance.</summary>
    private Html Others(IReadOnlyList<AdminRow> listed)
    {
        var others = (from endpoint in settings.WebhookEndpoints.Values
                      from site in sites.Sites
                      where endpoint.Types.Any(type => endpoint.Accepts(site.Name, type))
                          && !listed.Any(row => row.Text("name") == endpoint.Name && row.Text("site") == site.Name && row.Text("environment") == site.Environment.Name)
                      orderby endpoint.Name, site.Environment.Name, site.Name
                      select (endpoint.Name, Site: site.Name, Environment: site.Environment.Name)).ToList();
        return Html.If(others.Count > 0, () => Html.Of(
            $"""
            <details class="others"><summary>Pause another receiver</summary>
            <ul>{Html.Join(others, other => Html.Of($"""<li><span>{other.Name} <span class="source">{other.Environment} / {other.Site}</span></span> {Pause(other.Environment, other.Site, other.Name)}</li>"""))}</ul></details>
            """));
    }
}
