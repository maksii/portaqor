using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Traverse;

namespace Portaqor.Admin.Pages;

internal sealed class SchedulesPage(AdminQueries queries, SiteRegistry sites, Registrations registrations, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/schedules";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var schedules = await queries.SchedulesAsync(cancellationToken);
        return new PageContent("Schedules", Html.Of(
            $"""
            {Html.If(settings.Paused, () => Html.Of($"""<p class="note warn">Automatic runs are paused after a restore.</p>"""))}
            {Parts.Table("Schedules", schedules, "There are no schedules.", [
                new("Name", row => Parts.Text(row.Text("name"))),
                new("Next run", row => settings.Paused ? Parts.None : Parts.Time(row.Time("next_due_at"))),
                new("Cron and time zone", row => Html.Of($"""<span class="code">{row.Text("cron")}</span> <span class="source">{row.Text("time_zone")}</span>""")),
                new("Last run queued", row => Parts.Time(row.Time("last_created_at"))),
                new("Last job", row => row.Id("last_job_id") is null ? Parts.None : row.Text("last_state") is { } state ? Parts.Job(row.Id("last_job_id"), Parts.State(state)) : Html.Of($"Job expired")),
                new("Site", row => Parts.Site(row, sites)),
                .. request.CanChange ? [new Column("Action", Run)] : Array.Empty<Column>()])}
            """));
    }

    private Html Run(AdminRow row)
    {
        // A schedule that this version does not know stays in the list until it is removed.
        var name = row.Text("name")!;
        if (!registrations.Schedules.TryGetValue(name, out var schedule)) return Html.Of($"Not registered");
        if (row.Text("last_state") is "running" or "queued" or "waiting") return Html.Of($"Run in progress");
        if (row.Text("site") != schedule.Sites[0].Name || row.Text("environment") != schedule.Sites[0].Environment.Name
            || row.Text("definition_hash") != Convert.ToHexStringLower(ScheduleRunner.Hash(schedule))) return Html.Of($"Different schedule version");
        return Parts.Button(
            "Run now", $"/admin/api/schedules/{Uri.EscapeDataString(name)}/run", $"Start an extra run of {name} now? Its regular schedule stays the same.", "Confirm run",
            label: $"Run now: {name}", schedule: row.Text("snapshot"));
    }
}
