using System.ComponentModel.DataAnnotations;
using Portaqor;

namespace Sample.Integration;

/// <summary>Power Automate, an API client and a signed webhook can each request the same notice.</summary>
public static class OrderAlerts
{
    public static void Register(PortaqorBuilder p, string[] sites, Func<string, bool> hasCaller)
    {
        var connector = hasCaller("orderflow");
        var api = hasCaller("flowapp");
        var webhook = hasCaller("warehouse");
        if (!connector && !api && !webhook) return;

        if (connector)
            p.Caller("orderflow", CallerSignIn.ApiKey("x-api-key")).OnSites(sites)
                .Event<OrderChange>("order.changed").EventId(change => change.EventId).Starts("orders.notify", _ => None.Value);
        if (api)
            p.Caller("flowapp", CallerSignIn.OAuth()).OnSites(sites)
                .Event<OrderChange>("order.changed").EventId(change => change.EventId).Starts("orders.notify", _ => None.Value);
        if (webhook)
            p.Caller("warehouse", CallerSignIn.StandardWebhooks()).OnSites(sites)
                .Event<OrderChange>("order.changed").Starts("orders.notify", _ => None.Value);

        // A role alone does not grant access to this order. Send a hint and let each reader refresh under their own permissions.
        p.Message<OrdersChanged>("orders.changed");
        p.Job<None, None>("orders.notify").WithoutRecord("The notice contains no order data.").OnSites(sites)
            .Allow(Rule.Callers("orderflow", "flowapp", "warehouse"))
            .Handle(async (context, _, cancel) =>
            {
                var audience = new LiveAudience(roles: ["Order Desk"]);
                await context.StepAsync("notify", (_, stop) => context.Live.SendAsync(audience, new OrdersChanged(), stop), cancel);
                return None.Value;
            });
    }
}

public sealed record OrderChange([StringLength(20, MinimumLength = 1)] string Number, [StringLength(200)] string? EventId = null);

public sealed record OrdersChanged;
