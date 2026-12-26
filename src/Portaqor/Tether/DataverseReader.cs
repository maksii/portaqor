using System.Net;
using System.Text.Json;
using System.Xml;
using Portaqor.Configuration;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>One page of a query. <see cref="Next"/> is null after the last one.</summary>
internal sealed record QueryResult(List<Row> Rows, QueryPage? Next);

/// <summary>Sends queries and reads their answers. Singleton, safe for concurrent use.</summary>
internal sealed class DataverseReader(DataverseClient client)
{
    /// <summary>Rows on a page when everything is read. Dataverse sends at most 5,000.</summary>
    public const int FullPage = 5000;

    /// <summary>Longer addresses go into a batch, which takes more.</summary>
    private const int LongestAddress = 8000;

    /// <summary>One longer address makes the whole batch fail.</summary>
    private const int LongestPart = 61000;

    private const int QuestionsInBatch = 100;
    private const int ParallelBatches = 4;

    /// <summary>Reads one page with one request.</summary>
    /// <param name="sender">Who sends.</param>
    /// <param name="plan">The query.</param>
    /// <param name="where">Which rows are allowed.</param>
    /// <param name="page">Which page.</param>
    /// <param name="cancellationToken">Ends the request.</param>
    public Task<QueryResult> ReadAsync(DataverseSender sender, QueryPlan plan, RowPredicate where, QueryPage page, CancellationToken cancellationToken) =>
        ReadAsync(sender, Question(plan, where, page), plan, page, cancellationToken);

    /// <summary>Reads one page of a query that was written elsewhere, as the application user.</summary>
    public Task<QueryResult> ReadAsync(DataverseSender sender, QueryPlan plan, QueryPage page, string fetchXml, CancellationToken cancellationToken) =>
        ReadAsync(sender, Question(plan.Table, fetchXml), plan, page, cancellationToken);

    /// <summary>
    /// The first row that fits each predicate, or null. All questions come with one request, or with one for every hundred. A partly failed
    /// answer throws, and so does one in another order.
    /// </summary>
    public async Task<Guid?[]> FindManyAsync(DataverseSender sender, IReadOnlyList<(TableInfo Table, RowPredicate Where)> questions, CancellationToken cancellationToken)
    {
        var found = new Guid?[questions.Count];
        // "Nothing" never reaches Dataverse.
        var asked = Enumerable.Range(0, questions.Count).Where(i => questions[i].Where is not RowPredicate.NoRow).ToList();
        await Parallel.ForEachAsync(asked.Chunk(QuestionsInBatch), new ParallelOptions { MaxDegreeOfParallelism = ParallelBatches, CancellationToken = cancellationToken }, async (some, token) =>
        {
            var parts = some.Select(i => Part(Question(questions[i].Table, QueryWriter.WriteQuestion(questions[i].Table.Name, questions[i].Table.PrimaryKey, questions[i].Where, Mark(i))))).ToList();
            var request = parts.Count == 1 ? Single(sender.Environment, parts[0]) : DataverseRequest.Batch(parts);
            using var answer = await client.SendAsync(sender, request, token);
            for (var i = 0; i < some.Length; i++) found[some[i]] = ReadMarked(request.Parts.Count == 0 ? answer : answer.Parts[i], questions[some[i]].Table.Name, Mark(some[i]));
        });

        return found;

        static string Mark(int question) => $"pq_{question}";
    }

    /// <summary>Reads all rows. A page that fails fails everything.</summary>
    public async Task<List<Row>> ReadAllAsync(DataverseSender sender, QueryPlan plan, RowPredicate where, CancellationToken cancellationToken) =>
        await FinishAsync(sender, plan, where, await ReadAsync(sender, plan, where, new QueryPage(FullPage), cancellationToken), cancellationToken);

    /// <summary>Reads all rows of several queries. Their first pages come with one request.</summary>
    public async Task<List<Row>[]> ReadAllAsync(DataverseSender sender, IReadOnlyList<QueryPlan> plans, CancellationToken cancellationToken)
    {
        if (plans.Count == 1) return [await ReadAllAsync(sender, plans[0], RowPredicate.Everything, cancellationToken)];
        var page = new QueryPage(FullPage);
        var results = new List<QueryResult>(plans.Count);
        using (var answer = await client.SendAsync(sender, DataverseRequest.Batch([.. plans.Select(plan => Part(Question(plan, RowPredicate.Everything, page)))]), cancellationToken))
        {
            for (var i = 0; i < plans.Count; i++) results.Add(Read(answer.Parts[i], plans[i], page));
        }

        return await Task.WhenAll(plans.Select((plan, i) => FinishAsync(sender, plan, RowPredicate.Everything, results[i], cancellationToken)));
    }

    /// <summary>A question alone: in the address, or in a batch when it is too long for that.</summary>
    private static DataverseRequest Single(EnvironmentRuntime environment, DataverseRequest question) =>
        DataverseClient.LengthOf(environment, question.Address) <= LongestAddress ? question : DataverseRequest.Batch([Part(question)]);

    /// <summary>A question inside a batch.</summary>
    private static DataverseRequest Part(DataverseRequest question) => DataverseClient.ApiPath.Length + question.Address.Length <= LongestPart ? question
        : throw new PortaqorException(ErrorCode.Failed, $"The query for '{question.Table}' is too long. Nothing was sent.");

    private static DataverseRequest Question(TableInfo table, string fetchXml) =>
        DataverseRequest.Get($"{table.EntitySet}?fetchXml={Uri.EscapeDataString(fetchXml)}", table.Name) with { Prefer = DataverseRequest.Annotations };

    private static DataverseRequest Question(QueryPlan plan, RowPredicate where, QueryPage page) =>
        Question(plan.Table, QueryWriter.Write(plan.Query, plan.Table.PrimaryKey, where, page)) with
        {
            Shape = () => QueryWriter.Write(plan.Query, plan.Table.PrimaryKey, where, page, withValues: false),
        };

    private async Task<QueryResult> ReadAsync(DataverseSender sender, DataverseRequest question, QueryPlan plan, QueryPage page, CancellationToken cancellationToken)
    {
        var request = Single(sender.Environment, question);
        using var answer = await client.SendAsync(sender, request, cancellationToken);
        return Read(request.Parts.Count == 0 ? answer : answer.Parts[^1], plan, page);
    }

    private static Guid? ReadMarked(DataverseAnswer answer, string table, string mark)
    {
        if (answer.Json is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("value"u8, out var rows) && rows.ValueKind is JsonValueKind.Array)
        {
            if (rows.GetArrayLength() == 0) return null;
            if (rows[0].TryGetProperty(mark, out var id) && id.TryGetGuid(out var found)) return found;
        }

        throw new PortaqorException(ErrorCode.Unavailable, $"Dataverse sent an answer that does not belong to the question about '{table}'.");
    }

    private async Task<List<Row>> FinishAsync(DataverseSender sender, QueryPlan plan, RowPredicate where, QueryResult first, CancellationToken cancellationToken)
    {
        var rows = first.Rows;
        for (var next = first.Next; next is { } page;)
        {
            var result = await ReadAsync(sender, plan, where, page, cancellationToken);
            rows.AddRange(result.Rows);
            next = result.Next;
        }

        return rows;
    }

    private static QueryResult Read(DataverseAnswer answer, QueryPlan plan, QueryPage page)
    {
        var json = answer.Json ?? default;
        // Answers in another order than the questions would give rows of the wrong table.
        if (json.ValueKind is not JsonValueKind.Object || !json.TryGetProperty("@odata.context"u8, out var context) || !IsFor(context.GetString()!, plan.Table.EntitySet))
            throw new PortaqorException(ErrorCode.Unavailable, $"Dataverse sent an answer that does not belong to the query for '{plan.Table.Name}'.");
        var rows = plan.Shape.ReadAll(json);
        var hasMore = json.TryGetProperty("@Microsoft.Dynamics.CRM.morerecords"u8, out var more) && more.ValueKind is JsonValueKind.True;
        if (!hasMore) return new QueryResult(rows, null);
        var cookie = json.TryGetProperty("@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"u8, out var text) && text.GetString() is { Length: > 0 } element ? ReadCookie(element) : null;
        return new QueryResult(rows, new QueryPage(page.Size, page.Number + 1, cookie));

        static bool IsFor(string context, string set)
        {
            var name = context.AsSpan(context.IndexOf('#', StringComparison.Ordinal) + 1);
            return name.StartsWith(set, StringComparison.Ordinal) && (name.Length == set.Length || name[set.Length] is '(' or '/');
        }
    }

    /// <summary>The cookie is encoded twice inside an element of its own.</summary>
    private static string? ReadCookie(string element)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(element), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            reader.MoveToContent();
            return reader.GetAttribute("pagingcookie") is { } cookie ? WebUtility.UrlDecode(WebUtility.UrlDecode(cookie)) : null;
        }
        catch (XmlException exception)
        {
            throw new PortaqorException(ErrorCode.Failed, "Dataverse sent a paging cookie in another form than expected.", exception);
        }
    }
}
