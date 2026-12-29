using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Vestige;

namespace Portaqor.Admin.Pages;

/// <summary>Who changed what, and by which rule.</summary>
internal sealed class AuditPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, StaffActions actions, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/audit";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = List(request, "/admin/audit");
        var entries = list.IsWrong ? new ListPage([], false) : await queries.AuditAsync(list.Filter, cancellationToken);
        return new PageContent("Audit", list.Results(() => Html.Of($"{Parts.Export(request, list, "audit")}{Table(entries.Rows, sites, settings.Admin!)}{list.Pages(entries, "id")}")));
    }

    /// <summary>The same filters for everything that shows the audit.</summary>
    internal ListRequest List(PageRequest request, string path)
    {
        var known = registrations.Calls.Select(call => call.Label)
            .Concat(actions.All.Select(action => $"staff {action.Name}")).Concat([StaffAudit.SignIn, StaffAudit.SignOut]).Distinct().Order(StringComparer.Ordinal).ToList();
        return new ListRequest(request, path, "", "operation").Sites(sites).Period().Work(known).Contact().Staff().Record().Reference().Job().Unknown();
    }

    /// <summary>The start of a job is an entry of its own. A later one says how the job ended.</summary>
    internal static string Outcome(AdminRow row) => row.Is("unknown") ? "Unknown" : (row.Text("outcome"), row.Is("is_start")) switch
    {
        (null, _) => "In progress",
        (AuditOutcome.Succeeded, true) => "Start accepted",
        ({ } outcome, true) => $"Start {Parts.Words(outcome).ToLowerInvariant()}",
        ({ } outcome, false) => Parts.Words(outcome),
    };

    private static string Tone(AdminRow row) => row.Is("unknown") ? "bad" : row.Text("outcome") is null || (row.Is("is_start") && row.Text("outcome") == AuditOutcome.Succeeded)
        ? "busy" : Parts.Tone(row.Text("outcome")!);

    internal static Html Table(IReadOnlyList<AdminRow> rows, SiteRegistry sites, AdminSettings admin) => Parts.Table(
        "Audit entries",
        rows,
        "No entries match.",
        new("Operation", row => Parts.Named(Parts.Job(row.Id("job_id"), Parts.Text(row.Text("operation"))), row, sites)),
        new("Outcome", row => Html.Of($"""<span class="state {Tone(row)}">{Outcome(row)}</span>""")),
        new("Time", row => Parts.Time(row.Time("intended_at"))),
        new("Who", row => row.Time("erased_at") is not null ? Html.Of($"Erased, {Parts.Time(row.Time("erased_at"))}") : Parts.Originator(row, "/admin/audit")),
        new("Record", row => Parts.Record(row, "/admin/audit", admin)),
        new("Rule", row => Html.Of($"""{Parts.Text(row.Text("rule"))}{Html.If(row.Texts("roles").Count > 0, () => Html.Of($"""<div class="source">Roles: {string.Join(", ", row.Texts("roles"))}</div>"""))}""")),
        new("Notes", row => Parts.Notes(row.Json("detail")), "wide"),
        new("Reference", row => Parts.Reference(row.Text("reference"))));
}
