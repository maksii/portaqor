using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>Everything about the number that a page shows to a visitor.</summary>
internal sealed class ReferencePage(AdminQueries queries, SiteRegistry sites, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/reference";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        if (ListRequest.Normalize(request.Query("number")) is not { } number) return new PageContent("Find a reference", Html.Of(
            $"""
            <p>Enter the eight characters shown on the error page to find related requests, jobs, audit entries and logs. You can leave out the hyphen.</p>
            {Search(null)}
            """));
        var found = await queries.ReferenceAsync(number, cancellationToken);
        var (problems, jobs, audit, log) = (found[0], found[1], found[2], found[3]);
        var trace = problems.Concat(jobs).Select(row => row.Text("trace_id")).FirstOrDefault(id => id is not null);
        return new PageContent($"Reference {number}", Html.Of(
            $"""
            {Search(number)}
            {Parts.Sections(("requests", "Requests", problems.Count > 0), ("jobs", "Jobs", jobs.Count > 0), ("audit", "Audit", audit.Count > 0), ("log", "Log", log.Count > 0))}
            {(Parts.Telemetry(settings.Admin!, trace, number) is { } link ? Html.Of($"<p>{link}</p>") : default)}
            {Html.If(problems.Count + jobs.Count + audit.Count + log.Count == 0, () => Html.Of(
                $"""<p class="empty">Nothing is stored under this reference. Check the number and try again. Older entries may have expired. For requests refused before sign-in, search the service log.</p>"""))}
            {Html.If(problems.Count > 0, () => Html.Of($"""<section aria-labelledby="requests"><h2 id="requests">Requests</h2>{Parts.Cut(problems, "requests")}{ProblemsPage.Table(problems, sites, settings.Admin!)}</section>"""))}
            {Html.If(jobs.Count > 0, () => Html.Of($"""<section aria-labelledby="jobs"><h2 id="jobs">Jobs</h2>{Parts.Cut(jobs, "jobs")}{JobsPage.Table(jobs, sites, "/admin/jobs", settings)}</section>"""))}
            {Html.If(audit.Count > 0, () => Html.Of($"""<section aria-labelledby="audit"><h2 id="audit">Audit</h2>{Parts.Cut(audit, "audit entries")}{AuditPage.Table(audit, sites, settings.Admin!)}</section>"""))}
            {Html.If(log.Count > 0, () => Html.Of($"""<section aria-labelledby="log"><h2 id="log">Log</h2>{Parts.Cut(log, "log entries")}{Parts.LogEntries(log)}</section>"""))}
            """));
    }

    internal static Html Search(string? number) => Html.Of(
        $"""
        <form class="filters search" method="get" action="/admin/reference" role="search" aria-label="Find a reference">{Fields.Input("number", "Reference number", number, [], required: true)}
        <div class="buttons"><button type="submit" class="primary">Find</button></div></form>
        """);
}
