using System.Collections.Frozen;
using Portaqor.Tether;

namespace Portaqor.Tests.Tether;

public sealed class ValueWriterTests
{
    /// <summary>The two kinds of date are two types in code, and whoever takes the wrong one reads which one the column takes.</summary>
    [Theory]
    [InlineData("Time", "takes a DateTimeOffset")]
    [InlineData("Date", "takes a DateOnly")]
    public async Task A_date_of_the_wrong_kind_is_refused_with_the_type_that_fits(string kind, string fits)
    {
        var column = new ColumnInfo("smp_shippedon", Enum.Parse<ColumnKind>(kind), true, true, true, [], FrozenDictionary<string, string>.Empty);
        var table = new TableInfo
        {
            Name = "smp_order", EntitySet = "smp_orders", PrimaryKey = "smp_orderid", PrimaryName = "smp_number", TypeCode = 1, HasVersions = true,
            TracksChanges = false, IsVirtual = false, Columns = new[] { column }.ToFrozenDictionary(entry => entry.Name), Lookups = [],
            ManyToMany = FrozenDictionary<string, ManyToManyRelationship>.Empty,
        };
        object wrong = column.Kind is ColumnKind.Time ? new DateOnly(2026, 5, 1) : new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new ValueWriter(null!)
            .WriteAsync(null!, table, new Dictionary<string, object?> { ["smp_shippedon"] = wrong }, null, TestContext.Current.CancellationToken));

        Assert.Contains(fits, refused.Message, StringComparison.Ordinal);
    }
}
