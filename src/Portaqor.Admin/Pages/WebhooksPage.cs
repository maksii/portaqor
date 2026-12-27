using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>Messages to other systems, and receivers that do not take them.</summary>
internal sealed class WebhooksPage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/webhooks";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = new ListRequest(request, "/admin/webhooks#all", "receiver", "").Sites(sites)
            .Kind("Receiver", settings.WebhookEndpoints.Keys.Order(StringComparer.Ordinal), inWords: false).Contact();
        var deliveries = list.IsWrong ? new ListPage([], false) : await queries.DeliveriesAsync(list.Filter, cancellationToken);
        var now = await queries.WaitingDeliveriesAsync(cancellationToken);
        var (waiting, receivers) = (now[0], now[1]);
        return new PageContent("Webhooks", Html.Of(
            $"""
            <nav class="jump deliveries" aria-label="On this page">
            <a href="#receivers">Failing or paused <b>{receivers.Count}</b></a>
            <a href="#waiting">Pending <b>{waiting.Count}{(waiting.Count == 20 ? "+" : "")}</b></a>
            <a href="#all">All messages</a>
            </nav>
            <section aria-labelledby="receivers"><h2 id="receivers">Failing and paused receivers</h2>
            {Parts.Table("Receivers that failed lately", receivers, "No receivers are failing or paused.", [
                new("Receiver", row => Parts.Named(Parts.Text(row.Text("name")), row, sites)),
                new("State", row => row.Time("paused_at") is null ? Html.Of($"""<span class="state warn">Failing</span>""") : Html.Of($"""<span class="state bad">Paused</span> since {Parts.Time(row.Time("paused_at"))}""")),
                new("Consecutive failures", row => Parts.Number(row.Number("failures")), "number"),
                new("Failing since", row => Parts.Time(row.Time("failing_since"))),
                .. request.CanChange ? [new Column("Action", Resume)] : Array.Empty<Column>()])}
            </section>
            <section aria-labelledby="waiting"><h2 id="waiting">Pending deliveries</h2>
            {Html.If(waiting.Count > 0, () => Html.Of($"""<p class="hint">Up to 20 messages, oldest first.</p>"""))}
            {Parts.Table("Messages that are not sent yet, at most 20", waiting, "No messages are waiting for delivery.",
                new("Message", row => Parts.Job(row.Id("job_id"), Parts.Text(row.Text("event_type")))),
                new("Receiver", row => Parts.Text(row.Text("endpoint"))),
                new("State", row => Parts.State(row.Text("state"))),
                new("Created", row => Parts.Time(row.Time("created_at"))),
                new("Next attempt", row => Parts.Time(row.Time("next_try_at"))),
                new("Attempts", row => Parts.Number(row.Number("tries")), "number"),
                new("Last response", Answer),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            <section aria-labelledby="all"><h2 id="all">All messages</h2>
            {list.Results(() => Html.Of($"{Table(deliveries.Rows, sites, request)}{list.Pages(deliveries, "id")}"))}
            </section>
            """));
    }

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, PageRequest request) => Parts.Table(
        "Messages to other systems",
        rows,
        "No messages match.",
        [
            new("Message", row => Parts.Named(row.Text("state") is null ? Parts.Text(row.Text("event_type")) : Parts.Job(row.Id("job_id"), Parts.Text(row.Text("event_type"))), row, sites)),
            new("Receiver", row => Parts.Text(row.Text("endpoint"))),
            new("State", row => Parts.State(row.Text("state"))),
            new("Created", row => Parts.Time(row.Time("created_at"))),
            new("Last response", row => Html.Of(
                $"""{Answer(row)}{Html.If(row.Time("last_try_at") is not null, () => Html.Of($"""<div class="source">Attempt {row.Number("tries")!.Value}, {Parts.Time(row.Time("last_try_at"))}</div>"""))}""")),
            new("Content", row => Parts.Hidden(row.Number("body_bytes")) ?? Parts.None),
            new("Contact", row => Parts.Contact(row.Id("contact_id"), "/admin/webhooks#all")),
            new("Reference", row => Parts.Reference(row.Text("reference"))),
            .. request.CanChange ? [new Column("Action", SendAgain)] : Array.Empty<Column>(),
        ]);

    internal static Html Answer(AdminRow row) => Html.Of(
        $"""{Html.If(row.Number("last_status") is not null, () => Html.Of($"""<span class="code">{row.Number("last_status")!.Value}</span> """))}{(row.Text("last_error") is { } error ? Html.Of($"{error}") : row.Number("last_status") is null ? Parts.None : default)}""");

    private static Html SendAgain(AdminRow row) => row.Text("state") is "queued" or "running" ? Html.Of($"""<span class="none">In progress</span>""") : Parts.Button(
        "Send again", $"/admin/api/deliveries/{row.Id("id")!.Value:D}/send",
        $"Queue {row.Text("event_type")} for {row.Text("endpoint")} again? The message keeps its ID. A receiver that does not check IDs may process it twice.", "Confirm resend", "danger", label: $"Send again: {row.Text("event_type")} to {row.Text("endpoint")}");

    private Html Resume(AdminRow row)
    {
        var (environment, site, name) = (row.Text("environment")!, row.Text("site")!, row.Text("name")!);
        if (row.Time("paused_at") is null) return Parts.None;
        return sites.Find(site)?.Environment.Name != environment ? Html.Of($"Site not configured in this environment") : Parts.Button(
            "Resume", $"/admin/api/endpoints/{Uri.EscapeDataString(site)}/{Uri.EscapeDataString(name)}/resume",
            $"Resume deliveries to {name} for {site} in {environment}? All queued messages for this receiver become eligible for delivery immediately.",
            "Confirm resume", "primary", $"Resume {name} for {site}", environment: environment);
    }
}
