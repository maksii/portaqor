using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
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
                // One delivery covers all the caller's sites. Keep its key stable across retries and changes in site order.
                // Dataverse compares text keys without regard to case, while event IDs are case-sensitive.
                var source = $"{context.Site.Environment}/{context.Originator.Name}/case.note/{note.CaseId:D}/{context.EventId}";
                var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
                await context.StepAsync("save", (_, stop) => context.AsApplication("note of a cloud flow on a case").UpsertAsync(
                    "smp_comment", ["smp_flowkey"], new
                    {
                        smp_flowkey = key,
                        smp_name = context.Reference,
                        smp_text = note.Text,
                        smp_caseid = new RowReference("smp_case", note.CaseId),
                    }, stop), cancellationToken);
                await context.StepAsync("notify", (_, stop) => context.Live.SendAsync("case", note.CaseId, new CommentAdded(null), stop), cancellationToken);
            });
    }
}

public sealed record CaseNote(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);
