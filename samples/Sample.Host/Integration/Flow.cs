using System.ComponentModel.DataAnnotations;
using Portaqor;
using Sample.Cases;
using Sample.Hosting;

namespace Sample.Integration;

/// <summary>
/// A cloud flow of Power Automate, with the custom connector of <c>deploy/power-automate</c>. It writes a note on a case, which is then in the
/// conversation of the case. Registered only when <c>Portaqor:Callers:flow</c> is configured, for the portals of the first organization.
/// </summary>
public static class Flow
{
    public static void Register(PortaqorBuilder p, SampleEnvironment environment)
    {
        p.Caller("flow", CallerSignIn.ApiKey("x-api-key")).OnSites(environment.Sites).Event<CaseNote>("case.note")
            // A flow that sends the same event again, with the same ID, writes no second note.
            .EventIdHeader("x-event-id")
            .Handle(async (context, note, cancellationToken) =>
            {
                await context.StepAsync("save", (_, stop) => context.AsApplication("note of a cloud flow on a case").CreateAsync(
                    "smp_comment", new { smp_name = context.Reference, smp_text = note.Text, smp_caseid = new RowReference("smp_case", note.CaseId) }, stop),
                    cancellationToken);
                await context.Live.SendAsync("case", note.CaseId, new CommentAdded(null), cancellationToken);
            });
    }
}

public sealed record CaseNote(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);
