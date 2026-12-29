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
                new("Last due time", LastDue),
                new("Last job", row => row.Id("last_job_id") is null ? Parts.None : row.Text("last_state") is { } state ? Parts.Job(row.Id("last_job_id"), Parts.State(state)) : Html.Of($"Job expired")),
                new("Site", row => Parts.Site(row, sites)),
                .. request.CanChange("schedule.run") ? [new Column("Action", Run)] : Array.Empty<Column>()])}
            """));
    }

    /// <summary>What became of the last due times. A run that somebody started by hand is not one of them.</summary>
    private static Html LastDue(AdminRow row)
    {
        if (row.Json("runs") is not { } runs) return Parts.None;
        var all = runs.EnumerateArray().Select(run => (Due: run.GetProperty("due_at").GetDateTimeOffset().UtcDateTime, Outcome: run.GetProperty("outcome").GetString()!, Skipped: run.GetProperty("skipped").GetInt32())).ToList();
        return Html.Of($"""{One(all[0])}{Html.If(all.Count > 1, () => Html.Of($"""<details><summary>Earlier</summary>{Html.Join(all.Skip(1), run => Html.Of($"""<div class="fact">{One(run)}</div>"""))}</details>"""))}""");

        static Html One((DateTime Due, string Outcome, int Skipped) run) => Html.Of(
            $"""<span class="state {Parts.Tone(run.Outcome)}">{Parts.Words(run.Outcome)}{Html.If(run.Skipped > 0, () => Html.Of($", {run.Skipped} {(run.Skipped == 1 ? "run" : "runs")}"))}</span> <span class="source">{Parts.Time(run.Due)}</span>""");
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
            "Run now", $"/admin/api/schedules/{Uri.EscapeDataString(name)}/run", $"Start an extra run of {name} now? Its regular schedule stays the same.{(settings.Paused ? " " + Parts.HeldText : "")}", "Confirm run",
            label: $"Run now: {name}", schedule: row.Text("snapshot"));
    }
}
