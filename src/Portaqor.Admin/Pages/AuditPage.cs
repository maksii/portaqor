using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin.Pages;

/// <summary>Who changed what, and by which rule.</summary>
internal sealed class AuditPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, StaffActions actions) : StaffPage
{
    public override string Path => "/audit";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var known = registrations.Calls.Select(call => call.Label).Concat(actions.All.Select(action => $"staff {action.Name}"));
        var list = new ListRequest(request, "/admin/audit", "", "operation").Sites(sites).Name("Operation", known.Order(StringComparer.Ordinal)).Contact().Reference().Job().Unknown();
        var entries = list.IsWrong ? new ListPage([], false) : await queries.AuditAsync(list.Filter, cancellationToken);
        return new PageContent("Audit", list.Results(() => Html.Of($"{Table(entries.Rows, sites)}{list.Pages(entries, "id")}")));
    }

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites) => Parts.Table(
        "Audit entries",
        rows,
        "No entries match.",
        new("Operation", row => Parts.Named(Parts.Job(row.Id("job_id"), Parts.Text(row.Text("operation"))), row, sites)),
        new("Outcome", row => row.Is("unknown") ? Html.Of($"""<span class="state bad">Unknown</span>""") : row.Text("outcome") is { } outcome ? Parts.State(outcome) : Html.Of($"""<span class="state busy">In progress</span>""")),
        new("Time", row => Parts.Time(row.Time("intended_at"))),
        new("Who", row => row.Time("erased_at") is not null ? Html.Of($"Erased, {Parts.Time(row.Time("erased_at"))}") : Parts.Originator(row, "/admin/audit")),
        new("Record", Parts.Record),
        new("Rule", row => Html.Of($"""{Parts.Text(row.Text("rule"))}{Html.If(row.Texts("roles").Count > 0, () => Html.Of($"""<div class="source">Roles: {string.Join(", ", row.Texts("roles"))}</div>"""))}""")),
        new("Notes", row => Parts.Notes(row.Json("detail")), "wide"),
        new("Reference", row => Parts.Reference(row.Text("reference"))));
}
