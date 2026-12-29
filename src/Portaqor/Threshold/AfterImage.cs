using Portaqor.Tether;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>A question about other rows: is there one with this ID in the column, for which the rest holds?</summary>
/// <param name="Table">Table of the other row.</param>
/// <param name="Column">Normally its primary key.</param>
/// <param name="Id">Value of the column.</param>
/// <param name="Rest">What must hold.</param>
internal sealed record RowQuestion(string Table, string Column, Guid Id, RowPredicate Rest)
{
    public RowPredicate Rest { get; } = Rest.Given(Column, Id);

    public RowPredicate Where => AllOf(Equal(Column, Id), Rest);

    public string Key { get; } = $"{Table}/{Column}/{Id:N}/{Rest.Key}";
}

/// <summary>What is known about a column that a write does not set.</summary>
internal enum Unset
{
    /// <summary>The row has a stored value. The condition stays, for the query.</summary>
    Stored,

    /// <summary>A new row. Dataverse can fill a default, so nobody knows the value, and the condition does not hold.</summary>
    Unknown,

    /// <summary>A new row whose values are not known yet, before the handler runs. The condition may still come true.</summary>
    Open,
}

/// <summary>
/// The row after a write. <see cref="Reduce"/> answers: what must hold for the stored row, so that the row after the write satisfies a predicate?
/// </summary>
/// <remarks>
/// <c>table</c>: Table of the row.<br/>
/// <c>values</c>: Only what the write sets.
/// </remarks>
internal sealed class AfterImage(TableInfo table, Unset unset, IReadOnlyDictionary<string, object?> values)
{
    /// <summary>
    /// What depends on another row is put to <paramref name="isTrue"/>: first to collect the questions, and then again with the answers.
    /// </summary>
    public RowPredicate Reduce(RowPredicate predicate, Func<RowQuestion, bool> isTrue)
    {
        switch (predicate)
        {
            case And and:
                return AllOf(and.Items.Select(item => Reduce(item, isTrue)));
            case Or or:
                return AnyOf(or.Items.Select(item => Reduce(item, isTrue)));
            case AsStored stored:
                return stored.Where;
            case Compare compare:
                if (TryGet(compare.Column, out var value)) return LocalCompare.HoldsAfterWrite(compare, value) ? Everything : Nothing;
                return IfUnset(compare.Column, predicate);
            case Exists exists:
                // The stored rows cannot answer for the time after the write.
                if (unset is Unset.Stored && LooksAtChanged(exists)) return Nothing;
                if (!TryGet(exists.To, out var target)) return IfUnset(exists.To, predicate);
                return Question(exists, target) is { } question && isTrue(question) ? Everything : Nothing;
            default:
                return predicate;
        }
    }

    private bool TryGet(string column, out object? value)
    {
        if (values.TryGetValue(column, out value)) return true;
        // The only default that is certain.
        if (unset is not Unset.Unknown || column != "statecode") return false;
        value = 0;
        return true;
    }

    // No other row can point to a row that is new, and nobody knows its ID.
    private RowPredicate IfUnset(string column, RowPredicate predicate) => unset switch
    {
        Unset.Stored => predicate,
        Unset.Open when column != table.PrimaryKey => Everything,
        _ => Nothing,
    };

    /// <summary>Null when no row can fit: the lookup is empty, or it points to another table than the one in question.</summary>
    private RowQuestion? Question(Exists exists, object? target)
    {
        if (target is not RowReference reference) return null;
        var isOnlyTarget = table.TryGetColumn(exists.To, out var column) && column.Targets.Count == 1;
        if (exists.Through is { } through)
            return isOnlyTarget ? new(through.Table, through.From, reference.Id, Related(exists.Table, exists.From, through.To, exists.Where)) : null;
        // With one target the table in the middle may have been left out, so the table in question is the next one.
        return isOnlyTarget || reference.Table == exists.Table ? new(exists.Table, exists.From, reference.Id, exists.Where) : null;
    }

    /// <summary>A related row is of the same table, so it can be this very row, and the write changes a column that is compared there.</summary>
    private bool LooksAtChanged(Exists exists) =>
        (exists.Table == table.Name && (values.ContainsKey(exists.From) || UsesChanged(exists.Where))) || Inner(exists.Where).Any(LooksAtChanged);

    private bool UsesChanged(RowPredicate where) => where switch
    {
        And and => and.Items.Any(UsesChanged),
        Or or => or.Items.Any(UsesChanged),
        Compare compare => values.ContainsKey(compare.Column),
        Exists exists => values.ContainsKey(exists.To),
        _ => false,
    };

    private static IEnumerable<Exists> Inner(RowPredicate where) => where switch
    {
        And and => and.Items.SelectMany(Inner),
        Or or => or.Items.SelectMany(Inner),
        Exists exists => [exists],
        _ => [],
    };
}
