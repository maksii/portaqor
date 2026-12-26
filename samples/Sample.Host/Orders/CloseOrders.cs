using Portaqor;

namespace Sample.Orders;

/// <summary>The nightly schedule and the staff Run now action both start this job.</summary>
public sealed class CloseOrders : IHandler<JobContext, None, Closed>
{
    public static void Register(PortaqorBuilder p) =>
        p.Job<None, Closed>("orders.close").WithoutRecord("Closes the shipped orders of all customers.").Allow(Rule.Systems())
            .Handle<CloseOrders>();

    public async Task<Closed> HandleAsync(JobContext context, None input, CancellationToken cancellationToken)
    {
        var orders = context.AsApplication("close shipped orders");
        var shipped = FetchQuery.From("smp_order").Where("smp_status", Comparison.Equal, OrderStatus.Shipped).OrderBy("smp_orderid");
        var closed = 0;
        for (var batch = 0; ; batch++)
        {
            // Updating the rows removes them from this query. Save the IDs before writing so a retry sees the same batch.
            var ids = await context.StepAsync($"find-{batch}", async (_, stop) =>
                (await orders.QueryAsync<Row>(shipped, new PageRequest(Size: 100), stop)).Items.Select(order => order.Id).ToArray(), cancellationToken);
            if (ids.Length == 0) break;

            closed += await context.StepAsync($"close-{batch}", async (_, stop) =>
            {
                var count = 0;
                foreach (var id in ids)
                {
                    // A previous attempt may have changed Dataverse before its step and notifications were saved.
                    var row = await orders.ReadAsync("smp_order", id, ["smp_status"], stop);
                    var status = row?.Get<OrderStatus>("smp_status");
                    if (status is not (OrderStatus.Shipped or OrderStatus.Closed)) continue;
                    if (status == OrderStatus.Shipped) await orders.UpdateAsync("smp_order", id, new { smp_status = OrderStatus.Closed }, stop);
                    await context.Live.ChangedAsync("order", id, stop);
                    count++;
                }

                return count;
            }, cancellationToken);
            await context.ReportAsync(new JobProgress(0, $"{closed} orders closed"), cancellationToken);
        }

        await context.ReportAsync(new JobProgress(100, $"{closed} orders closed"), cancellationToken);
        return new Closed(closed);
    }
}

/// <summary>Values of the choice in Dataverse.</summary>
public enum OrderStatus { Open = 192350000, Shipped = 192350001, Closed = 192350002 }

public sealed record Closed(int Orders);
