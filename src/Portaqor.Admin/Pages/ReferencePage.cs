using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>Everything about the number that a page shows to a visitor.</summary>
internal sealed class ReferencePage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/reference";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        if (ListRequest.Normalize(request.Query("number")) is not { } number) return new PageContent("Find a reference", Search(null));
        var found = await queries.ReferenceAsync(number, cancellationToken);
        var (problems, jobs, audit, log) = (found[0], found[1], found[2], found[3]);
        var trace = problems.Concat(jobs).Select(row => row.Text("trace_id")).FirstOrDefault(id => id is not null);
        return new PageContent($"Reference {number}", Html.Of(
            $"""
            {Search(number)}
            {(Parts.Telemetry(settings.Admin!, trace, number) is { } link ? Html.Of($"<p>{link}</p>") : default)}
            {Html.If(problems.Count + jobs.Count + audit.Count + log.Count == 0, () => Html.Of(
                $"""<p class="empty">Nothing is stored under this reference. It may be older than the time for which entries are kept, or the call was refused before Portaqor knew who asked. Such calls are only in the log of the service.</p>"""))}
            {Html.If(problems.Count > 0, () => Html.Of($"""<section aria-labelledby="requests"><h2 id="requests">Requests</h2>{ProblemsPage.Table(problems, sites)}</section>"""))}
            {Html.If(jobs.Count > 0, () => Html.Of($"""<section aria-labelledby="jobs"><h2 id="jobs">Jobs</h2>{JobsPage.Table(jobs, sites, "/admin/jobs")}</section>"""))}
            {Html.If(audit.Count > 0, () => Html.Of($"""<section aria-labelledby="audit"><h2 id="audit">Audit</h2>{AuditPage.Table(audit, sites)}</section>"""))}
            {Html.If(log.Count > 0, () => Html.Of($"""<section aria-labelledby="log"><h2 id="log">Log</h2>{Parts.LogEntries(log)}</section>"""))}
            """));
    }

    internal static Html Search(string? number) => Html.Of(
        $"""
        <form class="filters" method="get" action="/admin/reference" role="search" aria-label="Find a reference">{Fields.Input("number", "Reference number", number, [])}
        <div class="buttons"><button type="submit" class="primary">Find</button></div></form>
        """);
}
