using Portaqor.Definitions;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Asks the rules of links about the rows at their other end, with Append. One for each write check.</summary>
/// <remarks>
/// With enhanced authorization Dataverse asks for both append privileges on every linked row. So a write by table permissions asks the baseline about each
/// of them too, whatever the rule of the link says. <c>asUser</c>: The write is sent as the user of the contact, so Dataverse applies the stored
/// filters and the baseline means the table permissions.
/// </remarks>
internal sealed class LinkedRows(RuleReader rules, ITableCatalog catalog, Caller caller, DataRules data, bool asUser)
{
    // Only an evaluator, or a question about a new row below it, decides by the single row. Every other answer is good for all rows of an import.
    private readonly Dictionary<(LinkRule Link, Guid? Id, Privilege Privilege), RowPredicate> _known = [];

    /// <summary>What must hold for the linked row.</summary>
    public async ValueTask<RowQuestion> QuestionAsync(LinkRule link, Guid id, CancellationToken cancellationToken)
    {
        var question = await QuestionAsync(link, id, Privilege.Append, cancellationToken);
        // With enhanced authorization the record of a new note needs Append To as well, also when a lookup names it and not Under.
        if (!caller.IsEnhanced || data is not { Table: DataRules.Notes, Target: TargetKind.Create } || link.Name != DataRules.NoteRecord || !(data.Rule.Contains<BaselineRule>() || link.Rule.Contains<BaselineRule>()))
            return question;
        var appended = await QuestionAsync(link with { Rule = Rule.Baseline() }, id, Privilege.AppendTo, cancellationToken);
        return new RowQuestion(question.Table, question.Column, question.Id, RowPredicate.AllOf(question.Rest, appended.Rest));
    }

    private async ValueTask<RowQuestion> QuestionAsync(LinkRule link, Guid id, Privilege privilege, CancellationToken cancellationToken)
    {
        if (await catalog.FindAsync(caller.Environment, link.Table, cancellationToken) is not { } table) throw new InvalidOperationException($"{data.Label}: the linked table '{link.Table}' does not exist.");
        (LinkRule, Guid?, Privilege) key = (link, link.Rule.AsksEachRow ? id : null, privilege);
        if (!_known.TryGetValue(key, out var where))
        {
            var question = new RuleQuestion
            {
                Caller = caller,
                Rule = link.Rule,
                Kind = TargetKind.Record,
                Table = link.Table,
                Privileges = privilege,
                RecordId = id,
                Input = WriteRules.InputOf(caller.Call),
                Baseline = asUser ? BaselineAs.Permissions : BaselineAs.Filtered,
            };
            var answer = await rules.AskAsync(question, cancellationToken);
            if (answer.IsNothing) question.Evaluations.ThrowIfOutage();
            _known.Add(key, where = answer.Where);
        }

        if (NeedsPortal && link.Rule is not BaselineRule)
            where = RowPredicate.AllOf(where, (await QuestionAsync(new LinkRule(link.Name, link.Table, null, Rule.Baseline()), id, privilege, cancellationToken)).Where);
        return new RowQuestion(table.Name, table.PrimaryKey, id, where);
    }

    /// <summary>Whether linked rows need the table permissions as well as their own rules.</summary>
    public bool NeedsPortal => caller.IsEnhanced && data.Rule.Contains<BaselineRule>();

    /// <summary>What a row must be so that a lookup that Portaqor fills may point to it.</summary>
    public ValueTask<RowQuestion> PortalAsync(string column, RowReference row, CancellationToken cancellationToken) =>
        QuestionAsync(new LinkRule(column, row.Table, null, Rule.Baseline()), row.Id, cancellationToken);

    public static PortaqorException Refused(LinkRule link) => WriteRules.Denied($"'{link.Name}': the row of '{link.Table}' does not exist, or its rule does not allow Append.");
}
