using System.Text.Json.Serialization;
using Portaqor;
using Sample.Orders;

namespace Sample.Integration;

/// <summary>The workforce plug-in requests a notice. The two system integrations call a second Dataverse action.</summary>
public static class OrderReview
{
    public static void Register(PortaqorBuilder p, string[] sites, Func<string, bool> hasCaller, bool workforceOAuth = false)
    {
        if (hasCaller("workforce")) RegisterWorkforce(p, sites, workforceOAuth);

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

    private static void RegisterWorkforce(PortaqorBuilder p, string[] sites, bool useOAuth)
    {
        var signIn = useOAuth ? CallerSignIn.OAuth() : CallerSignIn.ApiKey("x-api-key");
        p.Caller("workforce", signIn).OnSites(sites)
            .DataversePlugin<ReviewSubmitted>("order.review").Starts("workforce.review");

        p.Message<OrderReviewNotice>("order.review.requested", "order");
        p.Job<ReviewSubmitted, None>("workforce.review")
            .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
            .OnSites(sites)
            .Allow(Rule.All(Rule.Callers("workforce"), Rule.Custom<OpenOrderOwner>()))
            .Handle(async (context, _, cancel) =>
            {
                // OrderModule checks the portal permissions of each reader following this order.
                var audience = new LiveAudience(roles: ["Order Desk"]);
                await context.StepAsync("notify", (_, stop) =>
                    context.Live.SendAsync("order", context.Record.Id, audience, new OrderReviewNotice(), stop), cancel);
                return None.Value;
            });
    }
}

public sealed record ReviewRequested(
    [property: JsonPropertyName("OrderId")] Guid OrderId,
    [property: JsonPropertyName("RequestId")] Guid RequestId);

public sealed record ReviewSubmitted(
    [property: JsonPropertyName("OrganizationId")] Guid OrganizationId,
    [property: JsonPropertyName("InitiatingUserId")] Guid InitiatingUserId,
    [property: JsonPropertyName("OrderId")] Guid OrderId,
    [property: JsonPropertyName("RequestId")] Guid RequestId) : IDataversePluginEvent;

public sealed record OrderReviewNotice;

/// <summary>The plug-in checks access at submission. Each job attempt checks current ownership and user status again.</summary>
public sealed class OpenOrderOwner : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        if (question.Input is not ReviewSubmitted input || question.RecordId != input.OrderId)
            return AccessAnswer.Deny("No matching review request.");

        // Only a named, enabled Entra user with read-write access mode can request review of their own open order.
        var query = FetchQuery.Parse($"""
            <fetch><entity name="smp_order">
              <attribute name="smp_orderid"/>
              <filter>
                <condition attribute="smp_orderid" operator="eq" value="{input.OrderId}"/>
                <condition attribute="statecode" operator="eq" value="0"/>
                <condition attribute="smp_status" operator="eq" value="{(int)OrderStatus.Open}"/>
              </filter>
              <link-entity name="systemuser" from="systemuserid" to="owninguser">
                <filter>
                  <condition attribute="systemuserid" operator="eq" value="{input.InitiatingUserId}"/>
                  <condition attribute="isdisabled" operator="eq" value="0"/>
                  <condition attribute="accessmode" operator="eq" value="0"/>
                  <condition attribute="systemmanagedusertype" operator="eq" value="0"/>
                  <condition attribute="applicationid" operator="null"/>
                  <condition attribute="azureactivedirectoryobjectid" operator="not-null"/>
                </filter>
              </link-entity>
            </entity></fetch>
            """);
        var orders = await question.AsApplication("check the order and its initiating owner")
            .QueryAsync<Row>(query, new PageRequest(Size: 1), cancellationToken);
        return orders.Items.Count == 1 ? AccessAnswer.Allow() : AccessAnswer.Deny("Only the active owner can submit an open order.");
    }
}
