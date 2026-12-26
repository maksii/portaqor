using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>What Portaqor holds for a short time: files on their way, and events for pages.</summary>
internal sealed class TemporaryPage(AdminQueries queries, SiteRegistry sites) : StaffPage
{
    public override string Path => "/temporary";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var results = await queries.TemporaryAsync(cancellationToken);
        return new PageContent("Temporary data", Html.Of(
            $"""
            <section aria-labelledby="files"><h2 id="files">Files</h2>
            {Parts.Table("Temporary files, the oldest first", results[0], "There are no temporary files.",
                new("Type", row => Parts.Text(row.Text("content_type"))),
                new("Size", row => Html.Of($"{Parts.Size(row.Number("size_bytes") ?? row.Number("reserved_bytes")!.Value)}"), "number"),
                new("State", row => row.Is("due") ? Html.Of($"""<span class="state quiet">Being deleted</span>""") : row.Time("completed_at") is null ? Html.Of($"""<span class="state busy">Being uploaded</span>""") : Html.Of($"""<span class="state good">Complete</span>""")),
                new("Scan", row => Parts.Text(row.Text("scan") is "none" ? null : Parts.Words(row.Text("scan")!))),
                new("Created", row => Parts.Time(row.Time("created_at"))),
                new("Job", row => row.Id("job_id") is null ? Parts.None : Parts.Job(row.Id("job_id"), Html.Of($"Open job"))),
                new("Contact", row => Parts.Contact(row.Id("contact_id"), "/admin/jobs")),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            <section aria-labelledby="events"><h2 id="events">Events for pages</h2>
            {Parts.Table("Events that open pages can still receive", results[1], "There are no events.",
                new("Kind", row => Html.Of($"{Parts.Words(row.Text("kind")!)}")),
                new("Site", row => Parts.Site(row, sites)),
                new("Events", row => Parts.Number(row.Number("events")), "number"),
                new("Oldest", row => Parts.Time(row.Time("oldest"))),
                new("Newest", row => Parts.Time(row.Time("newest"))))}
            </section>
            """));
    }
}
