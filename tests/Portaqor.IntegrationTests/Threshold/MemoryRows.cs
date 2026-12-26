using Portaqor.TestKit;
using Portaqor.Threshold;
using static Portaqor.Threshold.RowPredicate;
using Reference = Portaqor.TestKit.Reference;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Evaluates a predicate over the rows of a fake Dataverse in this process, without FetchXML. A second reading of what a predicate means.</summary>
internal static class MemoryRows
{
    public static HashSet<Guid> Matching(FakeDataverse d, string table, RowPredicate where) => [.. d.Rows(table).Where(row => Fits(d, row, where)).Select(row => row.Id)];

    public static bool Fits(FakeDataverse d, DataverseRow row, RowPredicate where) => where switch
    {
        NoRow => false,
        EveryRow => true,
        And and => and.Items.All(item => Fits(d, row, item)),
        Or or => or.Items.Any(item => Fits(d, row, item)),
        Compare compare => Compares(compare, Value(row, compare.Column)),
        Exists { Through: null } exists => Value(row, exists.To) is Guid id && d.Rows(exists.Table).Any(other => Equals(Value(other, exists.From), id) && Fits(d, other, exists.Where)),
        Exists { Through: { } through } exists => Value(row, exists.To) is Guid id
            && d.Rows(through.Table).Where(link => Equals(link[through.From], id)).Any(link => d.Rows(exists.Table).Any(other => Equals(Value(other, exists.From), link[through.To]) && Fits(d, other, exists.Where))),
        _ => throw new NotSupportedException(where.GetType().Name),
    };

    private static object? Value(DataverseRow row, string column) => column == row.Table.Id ? row.Id : row[column] switch
    {
        Reference reference => reference.Id,
        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
        var value => value,
    };

    private static bool Compares(Compare compare, object? value) => compare.Operator switch
    {
        CompareOperator.IsNull => value is null,
        CompareOperator.IsNotNull => value is not null,
        CompareOperator.Equal or CompareOperator.In => value is not null && compare.Values.Any(value.Equals),
        _ when value is null => false,
        CompareOperator.LessThan => Order(value, compare) < 0,
        CompareOperator.LessOrEqual => Order(value, compare) <= 0,
        CompareOperator.GreaterThan => Order(value, compare) > 0,
        _ => Order(value, compare) >= 0,
    };

    private static int Order(object value, Compare compare) => ((IComparable)value).CompareTo(compare.Values[0]);
}
