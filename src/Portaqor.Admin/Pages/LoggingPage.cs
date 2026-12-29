using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Traverse;

namespace Portaqor.Admin.Pages;

/// <summary>Detailed logging for one contact, operation or job.</summary>
internal sealed class LoggingPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, IEnumerable<IWorkSource> work, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/logging";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var switches = await queries.LogSwitchesAsync(settings.Diagnostics.MaxDetailHours, cancellationToken);
        return new PageContent("Detailed logging", Html.Of(
            $"""
            <p>Detailed logging records steps, timings and queries without their values. Only fields your developers allow can include data. Logging stops at the end of the selected period.</p>
            {Parts.Table("Active logging sessions", switches, "Detailed logging is off.", [
                new("Scope", row => Html.Of($"""{Parts.Words(row.Text("kind")!)} <span class="code id">{row.Id("contact_id")?.ToString("D") ?? row.Text("value")}</span>""")),
                new("Ends", row => Parts.Time(row.Time("expires_at"))),
                new("Started", row => Parts.Time(row.Time("created_at"))),
                new("Started by", row => Parts.By(row.Text("created_by"))),
                new("Environment", row => Html.Of($"{row.Text("environment") ?? "All"}")),
                .. request.CanStop("log.end") ? [new Column("Action", End)] : Array.Empty<Column>()])}
            {Html.If(settings.Diagnostics.MaxDetailHours > 0 && request.CanChange("log.detail"), () => Form(request))}
            """));
    }

    private static Html End(AdminRow row) => Parts.Button(
        "Switch off", $"/admin/api/logging/{row.Id("id")!.Value:D}/end", $"Stop detailed logging for {row.Text("kind")} {row.Id("contact_id")?.ToString("D") ?? row.Text("value")} now?", "Confirm stop", label: $"Switch off detailed logging for {row.Text("kind")} {row.Id("contact_id")?.ToString("D") ?? row.Text("value")}");

    private Html Form(PageRequest request)
    {
        int[] hours = [1, 4, 8, 24];
        var choices = hours.Where(value => value < settings.Diagnostics.MaxDetailHours).Append(settings.Diagnostics.MaxDetailHours)
            .Select(value => (value.ToString(System.Globalization.CultureInfo.InvariantCulture), value == 1 ? "1 hour" : $"{value} hours"));
        var jobs = work.SelectMany(source => source.Types).Select(type => type.Name).Distinct().Order(StringComparer.Ordinal);
        return Html.Of(
            $"""
            <section aria-labelledby="new"><h2 id="new">Start detailed logging</h2>
            <form class="filters logging" method="post" data-post="/admin/api/logging">
            {Fields.Choice("kind", "Log activity for", request.Query("kind") ?? "contact", [("contact", "Contact"), ("operation", "Operation"), ("job", "Job")])}
            {Fields.Input("value", "Contact ID, operation, job ID or job type", request.Query("value"), [], required: true)}
            {Fields.Suggestions("operation", registrations.Operations.Keys.Order(StringComparer.Ordinal))}
            {Fields.Suggestions("job", jobs)}
            {Html.If(sites.Environments.Count > 1, () => Fields.Choice("environment", "Environment", null, [("", "All"), .. sites.Environments.Select(environment => (environment.Name, environment.Name))]))}
            {Fields.Choice("hours", "Duration", "1", choices)}
            {StaffView.Reason(settings.Admin!, "f-reason")}
            <div class="buttons"><button type="submit" disabled class="primary">Switch on</button></div></form></section>
            """);
    }
}
