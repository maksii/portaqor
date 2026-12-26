using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Admin.Pages;

/// <summary>Events that other systems sent. Each has started one job.</summary>
internal sealed class IncomingPage(AdminQueries queries, SiteRegistry sites, Registrations registrations) : StaffPage
{
    public override string Path => "/incoming";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var list = new ListRequest(request, "/admin/incoming", "caller", "event").Sites(sites, withSite: false)
            .Kind("From", registrations.Callers.Keys.Order(StringComparer.Ordinal), inWords: false)
            .Name("Event", registrations.Callers.Values.SelectMany(caller => caller.Events.Keys).Distinct().Order(StringComparer.Ordinal)).Contact();
        var events = list.IsWrong ? new ListPage([], false) : await queries.IncomingAsync(list.Filter, cancellationToken);
        return new PageContent("Incoming events", Html.Of(
            $"""
            {list.Form()}
            {Parts.Table("Events from other systems", events.Rows, "No events match.",
                new("Event", row => Parts.Named(Parts.Text(row.Text("event")), row, sites)),
                new("From", row => Parts.Text(row.Text("caller"))),
                new("Received", row => Parts.Time(row.Time("received_at"))),
                new("Job", row => row.Text("state") is { } state ? Parts.Job(row.Id("job_id"), Parts.State(state)) : Html.Of($"Deleted after its time")),
                new("Repeated", row => Parts.Number(row.Number("duplicates")), "number"),
                new("Event ID", row => Parts.Code(row.Text("event_id")), "wide"),
                new("Contact", row => Parts.Contact(row.Id("contact_id"), "/admin/incoming")),
                new("Reference", row => Parts.Reference(row.Text("reference"))))}
            {list.Pages(events, "job_id")}
            """));
    }
}
