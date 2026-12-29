using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>Questions about the form of a predicate. None of them asks Dataverse.</summary>
internal static class PredicateExtensions
{
    /// <summary>Joins that a query with this predicate has, at all levels.</summary>
    public static int CountLinks(this RowPredicate predicate) => predicate switch
    {
        And and => and.Items.Sum(CountLinks),
        Or or => or.Items.Sum(CountLinks),
        Exists exists => (exists.Through is null ? 1 : 2) + exists.Where.CountLinks(),
        _ => 0,
    };

    public static int CountConditions(this RowPredicate predicate) => predicate switch
    {
        And and => and.Items.Sum(CountConditions),
        Or or => or.Items.Sum(CountConditions),
        Exists exists => exists.Where.CountConditions(),
        Compare => 1,
        _ => 0,
    };

    /// <summary>A related row has to be found through another related row.</summary>
    public static bool HasNestedLinks(this RowPredicate predicate) => predicate switch
    {
        And and => and.Items.Any(HasNestedLinks),
        Or or => or.Items.Any(HasNestedLinks),
        Exists exists => exists.Through is not null || exists.Where.CountLinks() > 0,
        _ => false,
    };

    /// <summary>
    /// The same predicate read from another column: when every part looks only at <paramref name="key"/>, it can be asked about a column that holds
    /// the same ID, and the table between them is not needed. Null when it looks at anything else.
    /// </summary>
    public static RowPredicate? ReadFrom(this RowPredicate predicate, string key, string column)
    {
        switch (predicate)
        {
            case NoRow:
                return Nothing;
            case EveryRow:
                return IsNotNull(column);
            case Compare compare when compare.Column == key && compare.Operator is CompareOperator.Equal or CompareOperator.In:
                return new Compare(column, compare.Operator, compare.Values);
            case Exists exists when exists.To == key:
                return Related(exists.Table, exists.From, column, exists.Where, exists.Through);
            case And and:
                return Parts(and.Items) is { } all ? AllOf(all) : null;
            case Or or:
                return Parts(or.Items) is { } any ? AnyOf(any) : null;
            default:
                return null;
        }

        List<RowPredicate>? Parts(IReadOnlyList<RowPredicate> items)
        {
            var parts = new List<RowPredicate>(items.Count);
            foreach (var item in items)
            {
                if (item.ReadFrom(key, column) is not { } part) return null;
                parts.Add(part);
            }

            return parts;
        }
    }

    /// <summary>What is left to ask when the value of an ID column is known already.</summary>
    public static RowPredicate Given(this RowPredicate predicate, string column, Guid id)
    {
        if (predicate is Compare compare && compare.Column == column)
            return LocalCompare.Holds(compare, id) ? Everything : Nothing;
        var items = predicate switch { And all => all.Items, Or any => any.Items, _ => null };
        if (items is null) return predicate;

        // A scope often uses one filter for hundreds of IDs. Preserve its cached key until a part actually changes.
        RowPredicate[]? changed = null;
        for (var i = 0; i < items.Count; i++)
        {
            var part = items[i].Given(column, id);
            if (!ReferenceEquals(part, items[i])) (changed ??= [.. items])[i] = part;
        }

        if (changed is null) return predicate;
        return predicate is And ? AllOf(changed) : AnyOf(changed);
    }

    /// <summary>
    /// True when <paramref name="asked"/> certainly holds for every row that <paramref name="known"/> allows. It only compares texts, so it can
    /// miss a case, and never claims a wrong one.
    /// </summary>
    public static bool Implies(this RowPredicate known, RowPredicate asked)
    {
        if (asked is EveryRow || known.Key == asked.Key) return true;
        if (known is And and && and.Items.Any(item => item.Implies(asked))) return true;
        if (known is Or or && or.Items.All(item => item.Implies(asked))) return true;
        return asked switch
        {
            And all => all.Items.All(known.Implies),
            Or any => any.Items.Any(known.Implies),
            _ => false,
        };
    }
}
