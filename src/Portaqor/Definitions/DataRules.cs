using System.Collections.Frozen;

namespace Portaqor.Definitions;

/// <summary>What a registration is about.</summary>
internal enum TargetKind
{
    /// <summary>No row that Portaqor could check.</summary>
    None,

    /// <summary>One row named by the caller.</summary>
    Record,

    /// <summary>One row that a custom rule finds.</summary>
    FoundRecord,

    List,

    Create,
}

/// <summary>
/// Everything a permission check needs to know about a registration: the rule, the table and the declared columns. Immutable and
/// complete; Threshold and Tether need nothing else from it.
/// </summary>
internal sealed record DataRules
{
    public const Privilege KnownPrivileges = Privilege.Read | Privilege.Create | Privilege.Write | Privilege.Delete | Privilege.Append | Privilege.AppendTo;

    /// <summary>Table of notes.</summary>
    public const string Notes = "annotation";

    /// <summary>Lookup of a note to its record.</summary>
    public const string NoteRecord = "objectid";

    /// <summary>For logs and explanations, such as <c>operation case.update</c>.</summary>
    public required string Label { get; init; }

    public required Rule Rule { get; init; }

    public TimeSpan MaxRecordAge { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan RecordAge(TimeSpan maxAge) => MaxRecordAge < maxAge ? MaxRecordAge : maxAge;

    public required TargetKind Target { get; init; }

    /// <summary>Null only for <see cref="TargetKind.None"/>.</summary>
    public string? Table { get; init; }

    /// <summary>Why there is no row, for <see cref="TargetKind.None"/>.</summary>
    public string? Reason { get; init; }

    /// <summary>The privileges that the registration names.</summary>
    public Privilege Named { get; init; }

    /// <summary>
    /// Further privileges that the caller must have, from <c>RequiresAlso</c>. They are only asked for: a handler gets no right from them, because
    /// what it may do is <see cref="Named"/>.
    /// </summary>
    public Privilege Also { get; init; }

    /// <summary>Columns of <see cref="Table"/> to read, filter and sort by.</summary>
    public FrozenSet<string> Reads { get; init; } = [];

    /// <summary>Columns of joined tables, by table.</summary>
    public FrozenDictionary<string, FrozenSet<string>> ReadsFrom { get; init; } = FrozenDictionary<string, FrozenSet<string>>.Empty;

    public FrozenSet<string> Writes { get; init; } = [];

    /// <summary>By column. A lookup to several tables has one entry for each table.</summary>
    public IReadOnlyList<LinkRule> Lookups { get; init; } = [];

    /// <summary>By relationship.</summary>
    public IReadOnlyList<LinkRule> Links { get; init; } = [];

    /// <summary>Columns and relationships that may be written although a permission uses them.</summary>
    public FrozenSet<string> ChangesAccess { get; init; } = [];

    public bool DeletesChildRows { get; init; }

    /// <summary>The parent of new rows.</summary>
    public UnderRule? Under { get; init; }

    /// <summary>
    /// Privileges to compile and combine with "and": the named ones, those of <see cref="Also"/>, Read when columns are read, and Append To when rows are linked
    /// under a rule that knows this privilege. An access path is asked for
    /// <see cref="ForPath"/> of each.
    /// </summary>
    public Privilege Required
    {
        get
        {
            var required = Named | Also;
            if (Reads.Count > 0 || ReadsFrom.Count > 0) required |= Privilege.Read;
            if ((Lookups.Count > 0 || Links.Count > 0 || Under is not null) && (Rule.Contains<BaselineRule>() || Rule.Contains<PathRule>())) required |= Privilege.AppendTo;
            return required;
        }
    }

    /// <summary>
    /// What an access path is asked for in place of a required privilege. For a new row whose only link is its parent this is Create instead
    /// of Append To: Create on a path means a new row below an allowed parent, so the path has decided about the link already. Every other
    /// part of the rule is asked for Append To.
    /// </summary>
    public Privilege ForPath(Privilege required) =>
        required is Privilege.AppendTo && Under is not null && Lookups.Count == 0 && Links.Count == 0 ? Privilege.Create : required;

    /// <summary>The same row under another rule: watching, cancelling or answering a job.</summary>
    public DataRules For(string label, Rule rule, Privilege named) => new()
    {
        Label = label,
        Rule = rule,
        MaxRecordAge = MaxRecordAge,
        Target = Target is TargetKind.FoundRecord ? TargetKind.Record : Target,
        Table = Table,
        Named = named,
    };
}

/// <summary>A lookup column or relationship that may be written.</summary>
/// <param name="Name">Column or relationship.</param>
/// <param name="Table">Table of the linked row.</param>
/// <param name="Id">Field of the input. The handler can then write only this row or null. Null: any row that passes the rule.</param>
/// <param name="Rule">Rule for the linked row, asked with Append.</param>
internal sealed record LinkRule(string Name, string Table, Func<object, Guid?>? Id, Rule Rule);

/// <summary>The parent of new rows. Its rule is the rule of the registration.</summary>
/// <param name="Column">Lookup of the new row, written by Portaqor.</param>
/// <param name="Table">Table of the parent.</param>
/// <param name="Id">Field of the input.</param>
internal sealed record UnderRule(string Column, string Table, Func<object, Guid> Id);
