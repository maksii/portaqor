using Portaqor.Configuration;
using Portaqor.Traverse;

namespace Portaqor.Admin.Pages;

/// <summary>All jobs, also those of events, catch-ups and outgoing webhooks.</summary>
internal sealed class JobsPage(AdminQueries queries, SiteRegistry sites, IEnumerable<IWorkSource> work, PortaqorSettings settings) : StaffPage
{
    internal static readonly string[] States = ["queued", "running", "waiting", "succeeded", "partly_succeeded", "failed", "cancelled", "denied"];

    public override string Path => "/jobs";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = List(request, "/admin/jobs");
        var jobs = list.IsWrong ? new ListPage([], false) : await queries.JobsAsync(list.Filter, cancellationToken);
        return new PageContent("Jobs", list.Results(() => Html.Of($"{Table(jobs.Rows, sites, "/admin/jobs", settings)}{list.Pages(jobs, "id")}")));
    }

    internal ListRequest List(PageRequest request, string path) => new ListRequest(request, path, "state", "type").Sites(sites).Period().Kind("State", States)
        .Name("Type", work.SelectMany(source => source.Types).Select(type => type.Name).Order(StringComparer.Ordinal)).Contact().Record().Reference().Job();

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, string contacts, PortaqorSettings settings) => Parts.Table(
        "Jobs",
        rows,
        "No jobs match.",
        new("Type", row => Parts.Named(Parts.Job(row.Id("id"), Parts.Text(row.Text("job_type"))), row, sites)),
        new("State", Progress),
        new("Created", row => Parts.Time(row.Time("created_at"))),
        new("Timing", row => Timing(row, settings.Paused)),
        new("Started by", row => Parts.Originator(row, contacts)),
        new("Record", row => Parts.Record(row, "/admin/jobs", settings.Admin!)),
        new("Failures", row => Html.Of($"{row.Number("failures")!.Value} of {row.Number("max_failures")!.Value}"), "number"),
        new("Error code", row => Parts.Code(row.Text("error_code"))),
        new("Reference", row => Parts.Reference(row.Text("reference"))));

    private static Html Timing(AdminRow row, bool paused) => row.Text("state") switch
    {
        "running" => Html.Of($"First started {Parts.Time(row.Time("started_at"))}"),
        "waiting" => Html.Of($"Waiting for {row.Text("wait_name")} until {Parts.Time(row.Time("wait_deadline"))}"),
        "queued" when Parts.IsHeld(row, paused) => Parts.Eligible(row, "run_after", paused),
        "queued" => Html.Of($"Eligible from {Parts.Eligible(row, "run_after", paused)}"),
        _ => Html.Of($"Ended {Parts.Time(row.Time("finished_at"))}"),
    };

    /// <summary>State, and for an unfinished job how far it is.</summary>
    internal static Html Progress(AdminRow row) => Html.Of(
        $"""{Parts.State(row.Text("state"))}{Html.If(row.Text("state") == "running" && row.Is("lease_expired"), () => Html.Of($""" <span class="state warn">Lease expired</span>"""))}{Html.If(row.Time("finished_at") is null && row.Number("percent") is not null, () => Html.Of(
            $""" <progress max="100" value="{row.Number("percent")!.Value}" aria-label="Progress"></progress> {row.Number("percent")!.Value}%"""))}{Html.If(row.Time("finished_at") is null && row.Text("step") is not null, () => Html.Of(
            $"""<div class="source">{row.Text("step")}</div>"""))}""");
}
