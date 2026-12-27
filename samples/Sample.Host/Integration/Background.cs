using Portaqor;
using Sample.Cases;
using Sample.Hosting;

namespace Sample.Integration;

/// <summary>
/// The work that no page starts, once for each Dataverse environment: the schedule, the catch-up and the webhooks of Dataverse. The caller of the first
/// environment is <c>dataverse</c>, those of the others end in the name of their environment.
/// </summary>
public static class Background
{
    public static void Register(PortaqorBuilder p, IReadOnlyList<SampleEnvironment> environments, Func<string, bool> hasCaller, bool workforceOAuth = false)
    {
        foreach (var environment in environments)
        {
            p.Schedule($"close-orders{environment.Suffix}", "0 3 * * *", "Europe/Berlin").OnSites(environment.Sites).Starts("orders.close", None.Value);

            // Finds every change of an order, also one whose webhook got lost.
            p.CatchUp($"orders{environment.Suffix}", "smp_order").Reads("smp_number").Every("*/15 * * * *").OnSites(environment.Sites)
                .Handle(async (context, changes, cancellationToken) =>
                {
                    foreach (var id in changes.Changed.Select(row => row.Id).Concat(changes.Deleted))
                        await context.Live.ChangedAsync("order", id, cancellationToken);
                });

            if (hasCaller($"dataverse{environment.Suffix}")) Dataverse(p, environment);
            if (environment.Primary && hasCaller("flow")) Flow.Register(p, environment);
            if (environment.Primary && hasCaller("erp")) Erp.RegisterCaller(p, environment.Sites);
            if (environment.Primary) OrderReview.Register(p, environment.Sites, hasCaller, workforceOAuth);
            if (environment.Primary) OrderAlerts.Register(p, environment.Sites, hasCaller);
        }
    }

    /// <summary>Changes that staff or a plug-in made in Dataverse, so that open pages show them.</summary>
    private static void Dataverse(PortaqorBuilder p, SampleEnvironment environment)
    {
        var dataverse = p.Caller($"dataverse{environment.Suffix}", CallerSignIn.ApiKey("x-portaqor-key")).OnSites(environment.Sites);
        dataverse.DataverseTableEvent("case-changed", "smp_case").Handle((context, change, cancellationToken) => context.Live.ChangedAsync("case", change.Row.Id, cancellationToken));
        dataverse.DataverseTableEvent("order-changed", "smp_order").Handle((context, change, cancellationToken) => context.Live.ChangedAsync("order", change.Row.Id, cancellationToken));
        dataverse.DataverseTableEvent("comment-changed", "smp_comment").Handle(async (context, change, cancellationToken) =>
        {
            var comment = await context.AsApplication("find the case of a comment").ReadAsync("smp_comment", change.Row.Id, ["smp_caseid"], cancellationToken);
            if (comment?.Get<Guid?>("smp_caseid") is { } id) await context.Live.SendAsync("case", id, new CommentAdded(null), cancellationToken);
        });

        // Roles, permissions and the rows of smp_access decide what somebody may see. What is remembered about them is forgotten.
        foreach (var name in (string[])["roles-changed", "access-changed"])
        {
            dataverse.DataverseEvent(name).Handle(async (context, _, cancellationToken) =>
            {
                foreach (var site in context.Sites) await context.Access.ClearSiteAsync(site.Name, cancellationToken);
            });
        }
    }
}
