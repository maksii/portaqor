using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin.Pages;

/// <summary>What Portaqor holds for a short time: files on their way, events for pages, and who and what is on live scopes.</summary>
internal sealed class TemporaryPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/temporary";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var results = await queries.TemporaryAsync(cancellationToken);
        return new PageContent("Temporary data", Html.Of(
            $"""
            <section aria-labelledby="files"><h2 id="files">Files</h2>
            <p class="hint">Oldest first. Uploads show reserved space until they finish.</p>
            {Parts.Cut(results[0], "files", "oldest")}
            {Parts.Table("Temporary files, the oldest first", results[0], "There are no temporary files.",
                new("Type", row => Parts.Text(row.Text("content_type"))),
                new("Size", row => Html.Of($"{Parts.Size(row.Number("size_bytes") ?? row.Number("reserved_bytes")!.Value)}"), "number"),
                new("State", FileState),
                new("Scan", row => Parts.Text(row.Text("scan") is "none" ? null : Parts.Words(row.Text("scan")!))),
                new("Created", row => Parts.Time(row.Time("created_at"))),
                new("Job", row => row.Id("job_id") is null ? Parts.None : Parts.Job(row.Id("job_id"), Html.Of($"Open job"))),
                new("Contact", row => Parts.Contact(row.Id("contact_id"), "/admin/jobs")),
                new("Site", row => Parts.Site(row, sites)))}
            </section>
            <section aria-labelledby="events"><h2 id="events">Live events</h2>
            {Parts.Table("Events that open pages can still receive", results[1], "No events are available for pages to replay.",
                new("Kind", row => Html.Of($"{Parts.Words(row.Text("kind")!)}")),
                new("Site", row => Parts.Site(row, sites)),
                new("Events", row => Parts.Number(row.Number("events")), "number"),
                new("Oldest", row => Parts.Time(row.Time("oldest"))),
                new("Newest", row => Parts.Time(row.Time("newest"))))}
            </section>
            <section aria-labelledby="scopes"><h2 id="scopes">Viewers and shared state</h2>
            <p class="hint">For each scope and key, how many contacts are present and what the application keeps there. Values are not shown.</p>
            {Parts.Cut(results[2], "keys", "busiest")}
            {Parts.Table("Live scopes with viewers or shared state", results[2], "Nobody is present on a scope, and no shared state is stored.",
                new("Scope", row => Parts.Named(Parts.Text(row.Text("scope")), row, sites)),
                new("Key", Key),
                new("Viewers", row => Parts.Number(row.Number("viewers")), "number"),
                new("Entries", row => Parts.Number(row.Number("entries")), "number"),
                new("Size", row => row.Number("bytes") is { } bytes ? Html.Of($"{Parts.Size(bytes)}") : Parts.None, "number"),
                new("Last change", row => Parts.Time(row.Time("changed_at"))),
                new("Expiry", row => row.Time("next_expiry") is not { } next ? Parts.None : next == row.Time("last_expiry") ? Parts.Time(next) : Html.Of($"{Parts.Time(next)} to {Parts.Time(row.Time("last_expiry"))}")))}
            </section>
            """));
    }

    private static Html FileState(AdminRow row) =>
        row.Is("due") ? Html.Of($"""<span class="state quiet">Due for deletion</span>""")
        : row.Time("completed_at") is null ? Html.Of($"""<span class="state busy">Uploading</span>""")
        : Html.Of($"""<span class="state good">Complete</span>""");

    /// <summary>The key of a scope about a table is a row, which has jobs and problems of its own.</summary>
    private Html Key(AdminRow row)
    {
        if (registrations.Scopes.GetValueOrDefault(row.Text("scope")!)?.Data.Table is not { } table || !Guid.TryParse(row.Text("scope_key"), out var id)) return Parts.Code(row.Text("scope_key"));
        return Html.Of($"""{table} <a class="code id" title="{id}" href="{Parts.Link("/admin/problems", ("record", id.ToString("D")))}">{id}</a>{Parts.OpenRecord(settings.Admin!, table, id, row.Text("environment"))}""");
    }
}
