using System.Net.Http.Json;
using Portaqor;

namespace Sample.Orders;

/// <summary>Whether there is an ERP system that hears of imported orders.</summary>
public sealed record ErpLink(bool Connected);

/// <summary>Reads the file, waits for somebody who approves, and writes the orders in steps. The ERP system hears of each step.</summary>
public sealed class ImportOrders(ErpLink erp) : IHandler<CreateJobContext, OrderImport, ImportResult>
{
    /// <summary>Orders that one step writes.</summary>
    public const int BatchSize = 10;

    public async Task<ImportResult> HandleAsync(CreateJobContext context, OrderImport input, CancellationToken cancellationToken)
    {
        // The handler starts from the top after every wait, so reading the file again is normal.
        await using var file = await context.File.OpenReadAsync(cancellationToken);
        var lines = await OrderFile.ReadAsync(file, context.File.Name, cancellationToken);
        // The same number twice in one file cannot become two orders.
        var orders = lines.Select(OrderLine.From).OfType<OrderLine>().DistinctBy(order => order.Number).ToList();
        var rejected = lines.Count - orders.Count;
        if (input.DryRun) return new ImportResult(0, rejected, RowsChecked: lines.Count);

        await ApprovalAsync(context, cancellationToken);
        foreach (var (number, batch) in orders.Chunk(BatchSize).Index())
        {
            rejected += await context.StepAsync($"batch-{number}", async (step, stop) =>
            {
                var written = await context.NewRecords.CreateManyAsync([.. batch.Select(order => order.Values)], stop);
                var failed = await RejectedAsync(context, input, batch, written.Failures, stop);
                if (erp.Connected) await TellErpAsync(context, number, batch.Length - failed, step.IdempotencyKey, stop);
                return failed;
            }, cancellationToken);

            var done = Math.Min(orders.Count, (number + 1) * BatchSize);
            await context.ReportAsync(new JobProgress(done * 100 / orders.Count, $"{done} of {orders.Count} orders"), cancellationToken);
        }

        return new ImportResult(lines.Count - rejected, rejected);
    }

    /// <summary>
    /// The rule of the input says who may approve. The starter passes it too, so an approval of the starter is passed over and the job waits for the
    /// next one.
    /// </summary>
    private static async Task ApprovalAsync(CreateJobContext context, CancellationToken cancellationToken)
    {
        while (true)
        {
            var approval = await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(20), cancellationToken);
            if (approval.From.ContactId == context.Originator.ContactId) continue;
            if (!approval.Value.Accepted) throw new PermanentJobException("The import was not approved.");
            return;
        }
    }

    /// <summary>
    /// A step that was interrupted runs again, and Dataverse then answers "conflict" for the orders that it had created. Those count as created.
    /// An order of the same number that belongs to another account does not: nothing of it was imported.
    /// </summary>
    private static async Task<int> RejectedAsync(
        CreateJobContext context, OrderImport input, OrderLine[] batch, IReadOnlyList<ItemFailure> failures, CancellationToken cancellationToken)
    {
        var conflicts = failures.Where(failure => failure.Reason == "conflict").Select(failure => (object)batch[failure.Index].Number).ToArray();
        if (conflicts.Length == 0) return failures.Count;

        var query = FetchQuery.From("smp_order").Select("smp_number")
            .Where("smp_accountid", Comparison.Equal, input.AccountId).Where("smp_number", Comparison.In, conflicts);
        var mine = await context.AsApplication("find the orders that exist already").QueryAsync<OrderNumber>(query, new PageRequest(Size: batch.Length), cancellationToken);
        return failures.Count - mine.Items.Count;
    }

    private static async Task TellErpAsync(CreateJobContext context, int batch, int orders, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "imports") { Content = JsonContent.Create(new ImportNotice(batch, orders)) };
        // The step can run again. The key tells the ERP system that it has seen this batch.
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var answer = await context.Service("erp").SendAsync(request, cancellationToken);
        answer.EnsureSuccessStatusCode();
    }
}

public sealed record ImportNotice(int Batch, int Orders);
