using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Portaqor;
using Sample.Orders;

namespace Sample.Integration;

/// <summary>
/// The ERP system, in both directions: Portaqor calls it as a named service, and it calls Portaqor as a caller with its own signature. It also decides
/// one operation by itself. Registered only when <c>Portaqor:Services:erp</c> is configured.
/// </summary>
public static class Erp
{
    public static void Register(PortaqorBuilder p, SampleTargets targets)
    {
        p.Service("erp", ServiceSignIn.ApiKey("x-api-key"));

        // Portaqor knows no permission model of its own for this: the ERP system says who may see a price.
        p.Operation<OrderKey, Price>("order.price").OnRecord("smp_order", input => input.OrderId, Privilege.Read)
            .Allow(Rule.All(Rule.Baseline(), Rule.Custom<ErpReleasesPrices>())).Reads("smp_number").ReadOnly()
            .Handle(async (context, _, cancellationToken) =>
            {
                var order = await context.Record.ReadAsync<OrderNumber>(cancellationToken);
                return (await context.Service("erp").GetFromJsonAsync<Price>($"prices/{Uri.EscapeDataString(order.Number)}", cancellationToken))!;
            });

        if (!targets.ErpCalls) return;
        p.Caller("erp", CallerSignIn.StandardWebhooks()).OnSites(targets.PrimarySites).Event<OrderShipped>("order.shipped")
            .Handle(async (context, input, cancellationToken) =>
            {
                var id = await context.StepAsync("save", (_, stop) => context.AsApplication("order shipped by the ERP system")
                    .UpsertAsync("smp_order", ["smp_number"], new { smp_number = input.Number, smp_status = OrderStatus.Shipped, smp_shippedon = input.On }, stop),
                    cancellationToken);
                await context.Live.ChangedAsync("order", id, cancellationToken);
            });
    }
}

/// <summary>Whether the ERP system calls, and the portals of the first organization.</summary>
public sealed record SampleTargets(bool ErpCalls, string[] PrimarySites);

/// <summary>
/// Asks the ERP system whether it releases the prices of the account of an order. A custom rule can use any system. Anything but a clear yes denies, as
/// does an error or a slow answer.
/// </summary>
public sealed class ErpReleasesPrices : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        if (question.RecordId is not { } order) return AccessAnswer.Deny("No order.");
        var row = await question.AsApplication("find the account of an order").ReadAsync("smp_order", order, ["smp_accountid"], cancellationToken);
        if (row?.Get<Guid?>("smp_accountid") is not { } account) return AccessAnswer.Deny("The order has no account.");

        var answer = await question.Service("erp").GetFromJsonAsync<PriceAccess>($"price-access/{account:D}", cancellationToken);
        return answer is { Allowed: true } ? AccessAnswer.Allow() : AccessAnswer.Deny("The ERP system does not release the prices of this account.");
    }
}

public sealed record OrderKey(Guid OrderId);

public sealed record Price(decimal Amount);

public sealed record PriceAccess(bool Allowed);

public sealed record OrderShipped([StringLength(20, MinimumLength = 1)] string Number, DateTimeOffset On);
