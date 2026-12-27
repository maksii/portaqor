using System.Collections.Frozen;
using Portaqor.Definitions;
using Portaqor.Tether;
using Portaqor.Threshold;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Tests.Threshold;

/// <summary>The row after a write: what is certain counts, and what is not certain never allows.</summary>
public sealed class AfterImageTests
{
    private static readonly Guid A = Guid.CreateVersion7(), B = Guid.CreateVersion7();

    internal static TableInfo Table(string name, params (string Column, ColumnKind Kind, string[] Targets)[] columns) => new()
    {
        Name = name,
        EntitySet = $"{name}s",
        PrimaryKey = $"{name}id",
        PrimaryName = "name",
        TypeCode = 1,
        HasVersions = true,
        TracksChanges = false,
        IsVirtual = false,
        Columns = columns.Append(($"{name}id", ColumnKind.Id, [])).ToFrozenDictionary(
            column => column.Item1, column => new ColumnInfo(column.Item1, column.Item2, true, true, true, column.Item3, FrozenDictionary<string, string>.Empty), StringComparer.Ordinal),
        Lookups = [],
        ManyToMany = FrozenDictionary<string, ManyToManyRelationship>.Empty,
    };

    private static readonly TableInfo Case = Table(
        "case", ("accountid", ColumnKind.Lookup, ["account"]), ("customerid", ColumnKind.Lookup, ["account", "contact"]), ("parentid", ColumnKind.Lookup, ["case"]), ("priority", ColumnKind.Number, []), ("title", ColumnKind.Text, []),
        ("statecode", ColumnKind.Choice, []));

    /// <summary>Reduces it, with an answer for the questions about other rows.</summary>
    private static RowPredicate After(RowPredicate where, Unset unset, Func<RowQuestion, bool>? isTrue, params (string Column, object? Value)[] values) =>
        new AfterImage(Case, unset, values.ToDictionary(value => value.Column, value => value.Value)).Reduce(where, isTrue ?? (_ => throw new InvalidOperationException("No question was expected.")));

    [Fact]
    public void The_handler_cannot_change_a_set_of_choices_after_it_was_checked()
    {
        var table = Table("case", ("choices", ColumnKind.Choices, []));
        var rules = new DataRules { Label = "test", Target = TargetKind.Record, Rule = Rule.SignedIn(), Table = table.Name, Writes = ["choices"] };
        int[] choices = [1, 2];
        var values = WriteRules.Declared(null!, rules, table, new Dictionary<string, object?> { ["choices"] = choices });
        choices[0] = 3;
        Assert.Equal([1, 2], Assert.IsType<int[]>(values["choices"]));
    }

    [Fact]
    public void A_written_value_is_judged_and_the_others_stay_in_the_query()
    {
        var where = AllOf(Equal("accountid", A), Equal("priority", 1));
        Assert.Equal(Equal("priority", 1).Key, After(where, Unset.Stored, null, ("accountid", new RowReference("account", A))).Key);
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("accountid", new RowReference("account", B))));
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("accountid", null)));
        Assert.Same(Everything, After(where, Unset.Stored, null, ("accountid", new RowReference("account", A)), ("priority", 1)));
        Assert.Equal(Equal("priority", 1).Key, After(AnyOf(Equal("accountid", A), Equal("priority", 1)), Unset.Stored, null, ("accountid", new RowReference("account", B))).Key);
    }

    /// <summary>A plugin or a default can fill a column of a new row. Only the state of a new row is certain.</summary>
    [Fact]
    public void A_new_row_has_no_value_that_nobody_set()
    {
        foreach (var where in new[] { Equal("priority", 1), IsNull("priority"), IsNotNull("priority"), Equal("caseid", A), Related("account", "accountid", "accountid", Everything), Related("task", "caseid", "caseid", Everything) })
        {
            Assert.Same(Nothing, After(where, Unset.Unknown, null));
            // Before the handler has run it can still come true, but nobody can know the ID of the new row.
            Assert.Same(where.Key.Contains("caseid", StringComparison.Ordinal) ? Nothing : Everything, After(where, Unset.Open, null));
        }

        Assert.Same(Everything, After(Equal("statecode", 0), Unset.Unknown, null));
        Assert.Same(Nothing, After(Equal("statecode", 1), Unset.Unknown, null));
        Assert.Same(Nothing, After(Equal("statecode", 0), Unset.Unknown, null, ("statecode", 1)));
        // An update leaves the state as it is stored.
        Assert.IsType<Compare>(After(Equal("statecode", 0), Unset.Stored, null));
    }

    [Fact]
    public void A_lookup_to_several_tables_counts_only_for_the_table_it_points_to()
    {
        var where = Related("account", "accountid", "customerid", Equal("primarycontactid", B));
        RowQuestion? asked = null;
        bool Yes(RowQuestion question)
        {
            asked = question;
            return true;
        }

        Assert.Same(Everything, After(where, Unset.Stored, Yes, ("customerid", new RowReference("account", A))));
        Assert.Equal(("account", "accountid", A, Equal("primarycontactid", B).Key), (asked!.Table, asked.Column, asked.Id, asked.Rest.Key));
        Assert.Same(Nothing, After(where, Unset.Stored, _ => false, ("customerid", new RowReference("account", A))));
        // The same ID of a contact, no value, or a value that is no lookup: there is nothing to ask.
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("customerid", new RowReference("contact", A))));
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("customerid", null)));
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("customerid", A)));
    }

    /// <summary>The parent of a case is a case, and the write can change that very row.</summary>
    [Fact]
    public void The_stored_rows_do_not_answer_for_a_column_that_changes()
    {
        var where = Related("case", "caseid", "parentid", Equal("accountid", A));
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("accountid", new RowReference("account", A))));
        Assert.Same(Nothing, After(where, Unset.Stored, null, ("parentid", new RowReference("case", B)), ("accountid", new RowReference("account", A))));
        // Also when the case comes later in the chain, and when the relationship itself changes.
        Assert.Same(Nothing, After(Related("account", "accountid", "accountid", Related("case", "accountid", "accountid", Equal("priority", 1))), Unset.Stored, null, ("priority", 1)));
        Assert.Same(Nothing, After(Related("case", "parentid", "caseid", Everything), Unset.Stored, null, ("parentid", new RowReference("case", B))));
        // Another column does not matter.
        Assert.IsType<Exists>(After(where, Unset.Stored, null, ("title", "x")));
    }

    [Theory]
    [InlineData("north", "north", true)]
    [InlineData("north", "North", false)]
    [InlineData("north", "north ", false)]
    [InlineData("1", 1, false)]
    [InlineData(1, "1", false)]
    [InlineData(1, true, false)]
    [InlineData(true, true, true)]
    [InlineData(1, 1L, true)]
    [InlineData(1, 1.0, true)]
    public void Values_are_compared_strictly(object wanted, object stored, bool isEqual)
    {
        Assert.Equal(isEqual, LocalCompare.Holds((Compare)Equal("a", wanted), stored));
        Assert.Equal(isEqual, LocalCompare.Holds((Compare)In("a", ["other", wanted]), stored));
        foreach (var @operator in new[] { CompareOperator.Equal, CompareOperator.LessThan, CompareOperator.LessOrEqual, CompareOperator.GreaterThan, CompareOperator.GreaterOrEqual })
        {
            Assert.False(LocalCompare.Holds(new Compare("a", @operator, [wanted]), null));
            Assert.False(LocalCompare.Holds(new Compare("a", @operator, [wanted]), new object()));
        }
    }

    /// <summary>Dataverse rounds a number to the precision of the column, cuts a time to seconds, and stores an empty text as nothing.</summary>
    [Fact]
    public void A_value_that_changes_while_it_is_stored_must_fit_before_and_after()
    {
        var time = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        (Compare Condition, object? Value, bool Holds)[] cases =
        [
            (new("a", CompareOperator.LessThan, [10m]), 9.4m, false), (new("a", CompareOperator.LessThan, [10m]), 8.9m, true), (new("a", CompareOperator.GreaterThan, [9m]), 9.4m, false), (new("a", CompareOperator.Equal, [9m]), 9.4m, false),
            (new("a", CompareOperator.Equal, [9m]), 9m, true), (new("a", CompareOperator.GreaterThan, [time]), time.AddMilliseconds(500), false), (new("a", CompareOperator.GreaterThan, [time]), time.AddSeconds(1), true),
            (new("a", CompareOperator.Equal, [9]), double.NaN, false), (new("a", CompareOperator.LessThan, [9]), double.PositiveInfinity, false),
            (new("a", CompareOperator.Equal, [1m]), 1.0000000000000002, false),
            (new("a", CompareOperator.In, [1m, 1.23m, 2m]), 1.23m, false),
            (new("a", CompareOperator.In, [1m, 1.2m, 1.23m, 2m]), 1.23m, true),
            ((Compare)IsNull("a"), "", false), ((Compare)IsNotNull("a"), " ", false), ((Compare)IsNotNull("a"), "x", true), ((Compare)IsNull("a"), null, true), ((Compare)IsNotNull("a"), Array.Empty<int>(), false), ((Compare)IsNull("a"), Array.Empty<int>(), false),
        ];
        foreach (var (condition, value, holds) in cases) Assert.True(holds == LocalCompare.HoldsAfterWrite(condition, value), $"{condition.Operator} {string.Join(' ', condition.Values)}, {value}");
    }
}
