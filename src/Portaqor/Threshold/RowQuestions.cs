using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Collects questions about other rows and asks them together. One for each write check.</summary>
internal sealed class RowQuestions(IDataverseConnection dataverse, IApplicationConnection application, ITableCatalog catalog, QueryPlanner planner, Caller caller)
{
    /// <summary>With more, the questions about one table and one rule become one query with many IDs.</summary>
    private const int MostSeparate = 20;

    private readonly Dictionary<string, RowQuestion> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _answers = new(StringComparer.Ordinal);

    /// <summary>The answer when it is known. Otherwise yes, and the question is asked the next time.</summary>
    public bool IsTrue(RowQuestion question)
    {
        if (question.Rest is RowPredicate.NoRow || question.Id == Guid.Empty) return false;
        // The facts about the caller say that his own row and his account exist.
        if (question.Rest is RowPredicate.EveryRow && ((question is { Table: "contact", Column: "contactid" } && question.Id == caller.ContactId) || (question is { Table: "account", Column: "accountid" } && question.Id == caller.Contact.ParentAccount))) return true;
        if (_answers.TryGetValue(question.Key, out var answer)) return answer;
        _open.TryAdd(question.Key, question);
        return true;
    }

    /// <summary>Evaluates something until every answer that it used is known. A "no" ends it at once.</summary>
    public async Task<bool> HoldsAsync(Func<bool> evaluate, CancellationToken cancellationToken)
    {
        do
        {
            if (!evaluate()) return false;
        }
        while (await AskAsync(cancellationToken));
        return true;
    }

    /// <summary>Asks everything that is open. False when nothing was.</summary>
    public async Task<bool> AskAsync(CancellationToken cancellationToken)
    {
        if (_open.Count == 0) return false;
        List<RowQuestion> open = [.. _open.Values];
        _open.Clear();
        if (open.Count > MostSeparate)
        {
            foreach (var group in open.GroupBy(question => (question.Table, question.Column, question.Rest.Key)))
            {
                // The answer of such a query is a list of primary keys.
                if (await catalog.FindAsync(caller.Environment, group.Key.Table, cancellationToken) is not { } table || table.PrimaryKey != group.Key.Column) continue;
                foreach (var part in group.Chunk(PathReader.MostIds)) await AskTogetherAsync(table, part, cancellationToken);
            }

            open.RemoveAll(question => _answers.ContainsKey(question.Key));
        }

        foreach (var part in open.Chunk(MostSeparate)) await AskSeparatelyAsync(part, cancellationToken);
        return true;
    }

    private async Task AskSeparatelyAsync(RowQuestion[] questions, CancellationToken cancellationToken)
    {
        var fitting = new List<(string, RowPredicate)>(questions.Length);
        foreach (var question in questions)
        {
            var (where, refusal) = await planner.FitAsync(caller.Environment, question.Table, question.Where, 0, 0, caller.Purpose, cancellationToken);
            // Too large is "no", as for the row itself.
            if (refusal is not null || where is RowPredicate.NoRow) _answers[question.Key] = false;
            else fitting.Add((question.Table, where));
        }

        if (fitting.Count == 0) return;
        var exist = await dataverse.ExistAsync(caller.Call, fitting, cancellationToken);
        if (exist.Count != fitting.Count) throw new PortaqorException(ErrorCode.Unavailable, "Dataverse gave another number of answers than questions.");
        var next = 0;
        foreach (var question in questions.Where(question => !_answers.ContainsKey(question.Key))) _answers[question.Key] = exist[next++];
    }

    private async Task AskTogetherAsync(TableInfo table, RowQuestion[] questions, CancellationToken cancellationToken)
    {
        var where = RowPredicate.AllOf(PathReader.In(table, [.. questions.Select(question => question.Id)]), questions[0].Rest);
        (where, var refusal) = await planner.FitAsync(caller.Environment, table.Name, where, 0, 0, caller.Purpose, cancellationToken);
        var found = refusal is not null ? [] : await application.FindIdsAsync(caller.Environment, table.Name, where, questions.Length, caller.Purpose, cancellationToken) ?? [];
        foreach (var question in questions) _answers[question.Key] = found.Contains(question.Id);
    }
}
