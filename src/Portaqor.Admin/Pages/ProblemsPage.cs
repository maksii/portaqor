using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin.Pages;

/// <summary>Denied and failed requests of pages.</summary>
internal sealed class ProblemsPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/problems";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = List(request, "/admin/problems");
        var problems = list.IsWrong ? new ListPage([], false) : await queries.ProblemsAsync(list.Filter, cancellationToken);
        return new PageContent("Problems", Html.Of(
            $"""
            {ReferencePage.Search(null)}
            <h2>Denied and failed requests</h2>
            {list.Results(() => Html.Of($"{Parts.Export(request, list, "problems")}{Table(problems.Rows, sites, settings.Admin!)}{list.Pages(problems, "id")}"))}
            <p class="hint">For requests refused before sign-in, see the <a href="/admin#refused">refusal counts</a> or search the service log by reference.</p>
            """));
    }

    internal ListRequest List(PageRequest request, string path)
    {
        var codes = Enum.GetValues<ErrorCode>().Select(ErrorCodes.Text).ToList();
        return new ListRequest(request, path, "code", "operation").Sites(sites).Period().Kind("Code", codes).ExceptKinds("Except codes", codes)
            .Work([.. registrations.Calls.Select(call => call.Label).Append("events").Distinct().Order(StringComparer.Ordinal)]).Contact().Record().Reference();
    }

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, AdminSettings admin) => Parts.Table(
        "Denied and failed requests",
        rows,
        "No requests match.",
        new("Request", row => Parts.Named(Parts.Text(row.Text("operation")), row, sites)),
        new("Code", row => Html.Of($"""{Parts.State(row.Text("code"))} <span class="code">{row.Number("status")!.Value}</span>""")),
        new("Time", row => Parts.Time(row.Time("at"))),
        new("Who", row => Parts.Originator(row, "/admin/problems")),
        new("Reason", row => Html.Of(
            $"""{Parts.Text(row.Text("reason"))}{Html.If(row.Text("rule") is not null, () => Html.Of($"""<div class="source">Rule: {row.Text("rule")}</div>"""))}"""), "wide"),
        new("Record", row => Parts.Record(row, "/admin/problems", admin)),
        new("Duration", row => Html.Of($"""{Parts.Milliseconds(row.Number("duration_ms"))}{Html.If(row.Json("timing") is not null, () => Html.Of($"""<div class="source">{Parts.Timing(row.Json("timing"))}</div>"""))}""")),
        new("Reference", row => Parts.Reference(row.Text("reference"))));
}
