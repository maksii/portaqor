using Portaqor.Configuration;
using Portaqor.Threshold;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Tests;

public sealed class RowPredicateTests
{
    private static readonly Guid Me = Guid.CreateVersion7();

    [Fact]
    public void All_of_nothing_throws_and_any_of_nothing_allows_nothing()
    {
        Assert.Throws<ArgumentException>(() => AllOf());
        Assert.Same(Nothing, AnyOf());
        Assert.Same(Nothing, In("a", []));
    }

    [Fact]
    public void Nothing_and_everything_are_absorbed()
    {
        var own = Equal("contactid", Me);

        Assert.Same(Nothing, AllOf(own, Nothing));
        Assert.Same(own, AllOf(own, Everything));
        Assert.Same(Everything, AllOf(Everything, Everything));
        Assert.Same(Everything, AnyOf(own, Everything));
        Assert.Same(own, AnyOf(Nothing, own));
        Assert.Same(Nothing, Related("account", "accountid", "smp_accountid", Nothing));
        Assert.IsType<Exists>(Related("account", "accountid", "smp_accountid", Everything));
    }

    [Fact]
    public void Equal_predicates_are_found_by_their_key()
    {
        var first = Related("account", "accountid", "smp_accountid", In("accountid", [Me, Guid.Empty]), new Intersect("i", "a", "b"));
        var second = Related("account", "accountid", "smp_accountid", In("accountid", [Guid.Empty, Me]), new Intersect("i", "a", "b"));

        Assert.NotEqual(first, second);
        Assert.Equal(first.Key, second.Key);
        Assert.Same(first, AnyOf(first, second));
        Assert.Equal(AnyOf(first, IsNull("x")).Key, AnyOf(IsNull("x"), second).Key);
    }

    [Fact]
    public void Different_predicates_have_different_keys()
    {
        RowPredicate[] all =
        [
            Nothing, Everything, Equal("a", 1), Equal("a", "1"), Equal("a", true), Equal("ab", 1), IsNull("a"), IsNotNull("a"),
            new Compare("a", CompareOperator.LessThan, [1]), In("a", ["b", "c"]), In("a", ["b:c", "x"]), In("a", ["b", "cx"]),
            AllOf(Equal("a", 1), Equal("b", 1)), AnyOf(Equal("a", 1), Equal("b", 1)),
            Related("t", "f", "o", Everything), Related("t", "fo", "", Everything), Related("t", "f", "o", Equal("a", 1)),
            Related("t", "f", "o", Everything, new Intersect("i", "a", "b")), Related("t", "f", "o", Everything, new Intersect("i", "b", "a")),
        ];

        Assert.Equal(all.Length, all.Select(predicate => predicate.Key).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Nested_lists_are_flattened()
    {
        var all = Assert.IsType<And>(AllOf(Equal("a", 1), AllOf(Equal("b", 1), Equal("a", 1))));

        Assert.Equal(2, all.Items.Count);
    }

    [Fact]
    public void A_comparison_needs_the_right_number_of_values()
    {
        Assert.Throws<ArgumentException>(() => new Compare("a", CompareOperator.Equal, []));
        Assert.Throws<ArgumentException>(() => new Compare("a", CompareOperator.In, []));
        Assert.Throws<ArgumentException>(() => new Compare("a", CompareOperator.IsNull, [1]));
        Assert.Throws<ArgumentException>(() => new Compare("a", CompareOperator.Equal, [null!]));
    }

    [Fact]
    public void Access_to_no_row_cannot_be_expressed_as_access()
    {
        Assert.Throws<ArgumentException>(() => new RowAccess.Application(Nothing));
    }
}
