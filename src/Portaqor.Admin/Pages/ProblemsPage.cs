using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin.Pages;

/// <summary>Denied and failed requests of pages.</summary>
internal sealed class ProblemsPage(AdminQueries queries, SiteRegistry sites, Registrations registrations) : StaffPage
{
    public override string Path => "/problems";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = new ListRequest(request, "/admin/problems", "code", "operation").Sites(sites)
            .Kind("Code", Enum.GetValues<ErrorCode>().Select(ErrorCodes.Text))
            .Name("Operation", registrations.Calls.Select(call => call.Label).Order(StringComparer.Ordinal)).Contact();
        var problems = list.IsWrong ? new ListPage([], false) : await queries.ProblemsAsync(list.Filter, cancellationToken);
        return new PageContent("Problems", Html.Of(
            $"""
            {ReferencePage.Search(null)}
            <h2>Denied and failed requests</h2>
            {list.Results(() => Html.Of($"{Table(problems.Rows, sites)}{list.Pages(problems, "id")}"))}
            <p class="hint">For requests refused before sign-in, see the <a href="/admin#refused">refusal counts</a> or search the service log by reference.</p>
            """));
    }

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites) => Parts.Table(
        "Denied and failed requests",
        rows,
        "No requests match.",
        new("Request", row => Parts.Named(Parts.Text(row.Text("operation")), row, sites)),
        new("Code", row => Html.Of($"""{Parts.State(row.Text("code"))} <span class="code">{row.Number("status")!.Value}</span>""")),
        new("Time", row => Parts.Time(row.Time("at"))),
        new("Who", row => Parts.Originator(row, "/admin/problems")),
        new("Reason", row => Html.Of(
            $"""{Parts.Text(row.Text("reason"))}{Html.If(row.Text("rule") is not null, () => Html.Of($"""<div class="source">Rule: {row.Text("rule")}</div>"""))}"""), "wide"),
        new("Record", Parts.Record),
        new("Duration", row => Html.Of($"""{Parts.Milliseconds(row.Number("duration_ms"))}{Html.If(row.Json("timing") is not null, () => Html.Of($"""<div class="source">{Parts.Timing(row.Json("timing"))}</div>"""))}""")),
        new("Reference", row => Parts.Reference(row.Text("reference"))));
}
