using Portaqor.Configuration;
using Portaqor.Traverse;

namespace Portaqor.Admin.Pages;

/// <summary>All jobs, also those of events, catch-ups and outgoing webhooks.</summary>
internal sealed class JobsPage(AdminQueries queries, SiteRegistry sites, IEnumerable<IWorkSource> work) : StaffPage
{
    internal static readonly string[] States = ["queued", "running", "waiting", "succeeded", "partly_succeeded", "failed", "cancelled", "denied"];

    public override string Path => "/jobs";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = new ListRequest(request, "/admin/jobs", "state", "type").Sites(sites).Kind("State", States)
            .Name("Type", work.SelectMany(source => source.Types).Select(type => type.Name).Order(StringComparer.Ordinal)).Contact().Reference().Job();
        var jobs = list.IsWrong ? new ListPage([], false) : await queries.JobsAsync(list.Filter, cancellationToken);
        return new PageContent("Jobs", list.Results(() => Html.Of($"{Table(jobs.Rows, sites, "/admin/jobs")}{list.Pages(jobs, "id")}")));
    }

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, string contacts) => Parts.Table(
        "Jobs",
        rows,
        "No jobs match.",
        new("Type", row => Parts.Named(Parts.Job(row.Id("id"), Parts.Text(row.Text("job_type"))), row, sites)),
        new("State", row => Progress(row)),
        new("Created", row => Parts.Time(row.Time("created_at"))),
        new("Timing", Timing),
        new("Started by", row => Parts.Originator(row, contacts)),
        new("Failures", row => Html.Of($"{row.Number("failures")!.Value} of {row.Number("max_failures")!.Value}"), "number"),
        new("Error code", row => Parts.Code(row.Text("error_code"))),
        new("Reference", row => Parts.Reference(row.Text("reference"))));

    private static Html Timing(AdminRow row) => row.Text("state") switch
    {
        "running" => Html.Of($"First started {Parts.Time(row.Time("started_at"))}"),
        "waiting" => Html.Of($"Waiting for {row.Text("wait_name")} until {Parts.Time(row.Time("wait_deadline"))}"),
        "queued" => Html.Of($"Eligible from {Parts.Time(row.Time("run_after"))}"),
        _ => Html.Of($"Ended {Parts.Time(row.Time("finished_at"))}"),
    };

    /// <summary>State, and for an unfinished job how far it is.</summary>
    internal static Html Progress(AdminRow row) => Html.Of(
        $"""{Parts.State(row.Text("state"))}{Html.If(row.Time("finished_at") is null && row.Number("percent") is not null, () => Html.Of(
            $""" <progress max="100" value="{row.Number("percent")!.Value}" aria-label="Progress"></progress> {row.Number("percent")!.Value}%"""))}{Html.If(row.Time("finished_at") is null && row.Text("step") is not null, () => Html.Of(
            $"""<div class="source">{row.Text("step")}</div>"""))}""");
}
