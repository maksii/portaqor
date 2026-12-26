using System.Text.Json;
using Portaqor.Configuration;

namespace Portaqor.Tether;

/// <summary>Reads changes and deletions with change tracking, always as the application user for jobs. Singleton, safe for concurrent use.</summary>
internal sealed class ChangeReader(DataverseClient client, QueryCompiler compiler)
{
    private const int PageSize = 500;

    /// <summary>
    /// One page. The marker is the query of the next address together with the columns, so a registration with other columns starts again. Its address
    /// is always made here, so a changed marker leads to no other table and no other host.
    /// </summary>
    public async Task<ChangePage> ReadAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken)
    {
        var plan = await compiler.CompileAsync(environment, table, columns.Order(StringComparer.Ordinal), QueryUse.Internal, null, cancellationToken);
        var select = plan.Shape.Select is { Length: > 0 } some ? some : plan.Table.PrimaryKey;
        string? query = null;
        if (marker is not null)
        {
            query = QueryOf(marker, select);
            if (query is null) return Again;
        }

        var request = DataverseRequest.Get($"{plan.Table.EntitySet}?{query ?? $"$select={select}"}", table) with
        {
            // Dataverse answers 400 "Invalid prefer header" when the annotations follow the page size here.
            Prefer = $"{DataverseRequest.Annotations},odata.track-changes,odata.maxpagesize={PageSize}",
        };
        try
        {
            using var answer = await client.SendAsync(DataverseSender.For(environment, DataversePurpose.Jobs), request, cancellationToken);
            return Read(answer.Json, plan, select);
        }
        catch (PortaqorException exception) when (marker is not null && exception.InnerException is DataverseException { Code: DataverseProblem.ExpiredMarker })
        {
            return Again;
        }
    }

    private static ChangePage Again => new([], [], null, false, true);

    private static ChangePage Read(JsonElement? answer, QueryPlan plan, string select)
    {
        try
        {
            var json = answer!.Value;
            var changed = new List<Row>();
            var deleted = new List<Guid>();
            foreach (var item in json.GetProperty("value"u8).EnumerateArray())
            {
                if (item.TryGetProperty("reason"u8, out var reason) && reason.ValueEquals("deleted"u8) && item.TryGetProperty("id"u8, out var id)) deleted.Add(id.GetGuid());
                else changed.Add(plan.Shape.ReadOne(item));
            }

            var hasMore = json.TryGetProperty("@odata.nextLink"u8, out var link);
            // Without a link the next run would miss changes.
            if (!hasMore) link = json.GetProperty("@odata.deltaLink"u8);
            return new ChangePage(changed, deleted, $"{select}\n{DataverseClient.QueryOf(link.GetString()!)}", hasMore, false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new PortaqorException(ErrorCode.Failed, $"Dataverse sent the changes of '{plan.Table.Name}' in another form than expected.", exception);
        }
    }

    private static string? QueryOf(string marker, string select)
    {
        var end = marker.IndexOf('\n', StringComparison.Ordinal);
        return end >= 0 && marker.AsSpan(0, end).SequenceEqual(select) ? marker[(end + 1)..] : null;
    }
}
