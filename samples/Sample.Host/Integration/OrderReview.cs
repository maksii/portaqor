using System.Text.Json.Serialization;
using Portaqor;

namespace Sample.Integration;

/// <summary>A plug-in requests a review. Only the registered job may call the second Dataverse action.</summary>
public static class OrderReview
{
    public static void Register(PortaqorBuilder p, string[] sites, Func<string, bool> hasCaller)
    {
        var plugin = hasCaller("plugin");
        var action = hasCaller("reviews");
        if (!plugin && !action) return;

        // A direct call from plug-in code, or a webhook step on the unbound custom API.
        if (plugin)
            p.Caller("plugin", CallerSignIn.ApiKey("x-api-key")).OnSites(sites)
                .Event<ReviewRequested>("order.review").EventId(input => input.RequestId.ToString("D")).Starts("order.review");
        if (action)
            p.Caller("reviews", CallerSignIn.ApiKey("x-portaqor-key")).OnSites(sites)
                .DataverseAction<ReviewRequested>("order.review", "smp_RequestReview").Starts("order.review");

        p.Job<ReviewRequested, None>("order.review")
            .WithoutRecord("The plug-in or webhook requests an order review.")
            .OnSites(sites)
            .Allow(Rule.Callers("plugin", "reviews"))
            .Handle(async (context, input, cancel) =>
            {
                // The action must remember RequestId too. It may have finished even if its reply got lost.
                await context.StepAsync("review", (_, stop) => context.AsApplication("review requested by the plug-in")
                    .ExecuteAsync<None>("smp_ReviewOrder", new { input.OrderId, input.RequestId }, stop), cancel);
                return None.Value;
            });
    }
}

public sealed record ReviewRequested(
    [property: JsonPropertyName("OrderId")] Guid OrderId,
    [property: JsonPropertyName("RequestId")] Guid RequestId);
