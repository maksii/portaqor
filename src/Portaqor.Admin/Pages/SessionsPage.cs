using Portaqor.Configuration;

namespace Portaqor.Admin.Pages;

/// <summary>Who is signed in here, and the way to end it for somebody else.</summary>
internal sealed class SessionsPage(StaffSessions sessions, PortaqorSettings settings) : StaffPage
{
    public override string Path => "/sessions";

    public override async Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken)
    {
        var people = await sessions.ListAsync(cancellationToken);
        // Viewers know their colleagues by the ID, as in the audit.
        var isAdmin = request.Staff.Role is StaffRole.Admin;
        var policy = settings.Admin!;
        var lifetime = policy.SessionLifetime == TimeSpan.FromHours(8) ? "8 hours" : Parts.Duration(policy.SessionLifetime);
        var check = policy.RoleCache == TimeSpan.Zero ? "whenever a page is opened"
            : $"at least every {(policy.RoleCache == TimeSpan.FromMinutes(5) ? "5 minutes" : Parts.Duration(policy.RoleCache))} while pages are opened";
        return new PageContent("Staff sessions", Html.Of(
            $"""
            <p>A session ends {(policy.IdleTimeout < policy.SessionLifetime ? $"{Parts.Duration(policy.IdleTimeout)} after the last action and " : "")}{lifetime} after the sign-in. Dataverse is asked for the role before every change, and {check}.</p>
            {Parts.Cut(people, "people")}
            {Parts.Table("People who are signed in", people, "Nobody is signed in.", [
                new("Person", row => Html.Of($"""{Html.If(isAdmin || row.Id("object_id") == request.Staff.ObjectId, () => Html.Of($"""<bdi>{row.Text("display_name")}</bdi> """))}{Parts.Staff(row.Id("object_id")?.ToString("D"))}{Html.If(row.Id("object_id") == request.Staff.ObjectId, () => Html.Of($""" <span class="source">you</span>"""))}""")),
                new("Role", row => Html.Of($"{(row.Text("role") == "admin" ? "Administrator" : "Viewer")}")),
                new("Sessions", row => Parts.Number(row.Number("sessions")), "number"),
                new("Signed in", row => Parts.Time(row.Time("created_at"))),
                new("Last action", row => Parts.Time(row.Time("seen_at"))),
                new("Role confirmed", row => Parts.Time(row.Time("role_checked_at"))),
                new("Ends", row => Parts.Time(row.Time("ends_at"))),
                .. request.CanStop("session.end") ? [new Column("Action", End)] : Array.Empty<Column>()])}
            <p class="hint">Ending the sessions does not take the role away. Remove the Portaqor role in Dataverse first when somebody must not come back.</p>
            """));
    }

    private static Html End(AdminRow row) => Parts.Button(
        "End all sessions", $"/admin/api/staff/{row.Id("object_id")!.Value:D}/end",
        $"End every session of {row.Text("display_name")} ({row.Id("object_id")!.Value:D})? The person can sign in again while the role remains.", "Confirm end", "danger",
        label: $"End all sessions of {row.Text("display_name")}, {row.Id("object_id")!.Value:D}");
}
