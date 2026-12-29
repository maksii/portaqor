using System.Collections.Frozen;
using CsCheck;
using Portaqor.Configuration;
using Portaqor.Tether;
using Portaqor.TestKit;
using Portaqor.Threshold;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Tests.Threshold;

/// <summary>What may be concluded from a predicate, and what of it fits into one query.</summary>
public sealed class PredicateTests
{
    private static readonly Guid[] Ids = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];

    // ------------------------------------------------------------------------------------------------ conclusions

    private static readonly Gen<RowPredicate> Leaf = Gen.OneOf(
        Gen.Const(Nothing), Gen.Const(Everything), Gen.Select(Gen.OneOf("id", "a", "b"), Gen.Int[0, 2], (column, value) => Equal(column, Ids[value])),
        Gen.Select(Gen.OneOf("id", "a", "b"), Gen.Int[0, 2], Gen.Int[0, 2], (column, first, second) => In(column, [Ids[first], Ids[second]])),
        Gen.OneOf("a", "b").Select(IsNull), Gen.OneOf("a", "b").Select(IsNotNull));

    private static readonly Gen<RowPredicate> Any = Gen.Recursive<RowPredicate>((depth, inner) => depth >= 3 ? Leaf : Gen.OneOf(
        Leaf, inner.Array[1, 3].Select(parts => AllOf(parts)), inner.Array[0, 3].Select(parts => AnyOf(parts))));

    private static readonly List<Dictionary<string, Guid?>> Rows =
        [.. from id in Ids from a in Ids.Cast<Guid?>().Append(null) from b in Ids.Cast<Guid?>().Append(null) select new Dictionary<string, Guid?> { ["id"] = id, ["a"] = a, ["b"] = b }];

    private static bool Fits(RowPredicate where, Dictionary<string, Guid?> row) => where switch
    {
        NoRow => false,
        EveryRow => true,
        And and => and.Items.All(item => Fits(item, row)),
        Or or => or.Items.Any(item => Fits(item, row)),
        Compare compare => LocalCompare.Holds(compare, row[compare.Column]),
        _ => throw new NotSupportedException(),
    };

    /// <summary>A decision is used again for a narrower question only when this says yes, so a wrong yes would open rows.</summary>
    [Fact]
    public void Conclusions_are_never_wrong()
    {
        var yes = 0;
        Gen.Select(Any, Any).Sample(
            (known, asked) =>
            {
                // Whoever has both parts has each of them, and whoever has one has either. "No row" is never asked about, because it is refused before.
                if (known is not NoRow && asked is not NoRow && (!(AllOf(known, asked) is NoRow || AllOf(known, asked).Implies(asked)) || !asked.Implies(AnyOf(known, asked)))) return false;
                if (!known.Implies(asked)) return true;
                Interlocked.Increment(ref yes);
                return Rows.All(row => !Fits(known, row) || Fits(asked, row));
            },
            iter: 20_000, threads: 2, print: pair => $"{pair.Item1.Key}\n{pair.Item2.Key}");
        Assert.InRange(yes, 1000, 19_000);
    }

    [Fact]
    public void What_is_left_after_the_ID_is_known_gives_the_same_answer() => Gen.Select(Any, Gen.Int[0, 2]).Sample(
        (where, index) => where.Given("id", Ids[index]) is var rest && Rows.Where(row => row["id"] == Ids[index]).All(row => Fits(where, row) == Fits(rest, row)),
        iter: 10_000, threads: 2, print: pair => pair.Item1.Key);

    [Fact]
    public void A_predicate_that_looks_only_at_the_ID_can_be_asked_about_a_lookup()
    {
        var some = 0;
        Any.Sample(
            where =>
            {
                if (where.ReadFrom("id", "c") is not { } moved) return true;
                Interlocked.Increment(ref some);
                return Rows.All(row => Fits(where, row) == Fits(moved, new Dictionary<string, Guid?> { ["c"] = row["id"] })) && !Fits(moved, new Dictionary<string, Guid?> { ["c"] = null });
            },
            iter: 20_000, threads: 2, print: where => where.Key);
        Assert.InRange(some, 500, 19_999);
    }

    // ------------------------------------------------------------------------------------------------ one query

    private static readonly EnvironmentRuntime Environment = TestModel.Create().Sites!.Environments[0];

    private static RowPredicate Joins(int count) => AnyOf(Enumerable.Range(0, count).Select(i => Related("child", $"parent{i}", "caseid", Equal("name", "x"))));

    private static RowPredicate Conditions(int count) => AnyOf(Enumerable.Range(0, count).Select(i => Equal($"c{i}", 1)));

    /// <summary>Nothing of these can be read first, so there is a clear refusal and no request.</summary>
    [Fact]
    public async Task What_is_too_large_is_refused_without_a_request()
    {
        var dataverse = new Connection(() => throw new InvalidOperationException("A request was sent."));
        var planner = new QueryPlanner(dataverse, new Catalog());
        async Task<string?> RefusalAsync(RowPredicate where, int links = 0, int conditions = 0) =>
            (await planner.FitAsync(Environment, "case", where, links, conditions, DataversePurpose.Pages, TestContext.Current.CancellationToken)) is var (fitted, refusal) && refusal is null == (fitted.Key == where.Key) ? refusal : throw new InvalidOperationException("Changed.");

        Assert.Null(await RefusalAsync(Joins(15)));
        Assert.Contains("16 joins", await RefusalAsync(Joins(16)), StringComparison.Ordinal);
        Assert.Null(await RefusalAsync(Conditions(500)));
        Assert.Contains("501 conditions", await RefusalAsync(Conditions(501)), StringComparison.Ordinal);
        // The query of the consumer needs its part.
        Assert.Null(await RefusalAsync(Joins(12), links: 3));
        Assert.NotNull(await RefusalAsync(Joins(12), links: 4));
        Assert.Null(await RefusalAsync(Conditions(480), conditions: 20));
        Assert.NotNull(await RefusalAsync(Conditions(480), conditions: 21));
        // A join counts as a condition too.
        Assert.Null(await RefusalAsync(AnyOf(Joins(10), Conditions(480))));
        Assert.NotNull(await RefusalAsync(AnyOf(Joins(10), Conditions(481))));
        Assert.Empty(dataverse.Asked);
    }

    /// <summary>What begins at few rows is read first, and the result allows the same rows.</summary>
    [Fact]
    public async Task What_can_be_read_first_becomes_a_list_of_IDs()
    {
        IReadOnlyList<Guid>? found = [Ids[0], Ids[1]];
        var dataverse = new Connection(() => found);
        var planner = new QueryPlanner(dataverse, new Catalog());
        // Sixteen ways to the accounts of a contact.
        var where = AnyOf(Enumerable.Range(0, 16).Select(i => Related("account", "accountid", "accountid", Equal($"c{i}", 1))));
        var (fitted, refusal) = await planner.FitAsync(Environment, "case", where, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken);
        Assert.Null(refusal);
        Assert.Equal(In("accountid", [Ids[0], Ids[1]]).Key, fitted.Key);
        Assert.Equal(16, dataverse.Asked.Count);

        // No row: nothing is allowed. Too many: refused and never cut.
        found = [];
        Assert.Same(Nothing, (await planner.FitAsync(Environment, "case", where, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken)).Where);
        found = null;
        (fitted, refusal) = await planner.FitAsync(Environment, "case", where, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken);
        Assert.Same(Nothing, fitted);
        Assert.Contains("never cut", refusal, StringComparison.Ordinal);

        // A lookup to several tables keeps the name of the table, because the same ID in another table is another row.
        found = [Ids[0]];
        where = AnyOf(Enumerable.Range(0, 16).Select(i => Related("account", "accountid", "customerid", Equal($"c{i}", 1))));
        fitted = (await planner.FitAsync(Environment, "case", where, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken)).Where;
        Assert.Equal(Related("account", "accountid", "customerid", Equal("accountid", Ids[0])).Key, fitted.Key);
    }

    [Theory]
    [InlineData("until is null or until > now", true, true, false)]
    [InlineData("until > now or until is null", false, false, false)]
    [InlineData("role is null", true, true, false)]
    [InlineData("until is null or until > now", true, false, true)]
    [InlineData("until > now", true, true, true)]
    public async Task A_path_cannot_take_a_hidden_value_for_an_empty_one(string condition, bool readable, bool secured, bool accepted)
    {
        var grant = AfterImageTests.Table("grant", ("contactid", ColumnKind.Lookup, ["contact"]), ("until", ColumnKind.Time, []), ("role", ColumnKind.Text, []));
        var where = PathConditionParser.Parse(condition);
        var columns = grant.Columns.ToDictionary();
        columns[where.Column] = columns[where.Column] with { CanRead = readable, IsSecured = secured };
        var catalog = new Catalog(grant with { Columns = columns.ToFrozenDictionary() });
        var settings = new AccessPathSettings("grants", "grants", "grant", [new PathStep("grant", "contactid", [where], false)], Privilege.Read);
        var problems = new List<string>();
        var path = await AccessPathCompiler.CompileAsync(catalog, Environment, settings, problems, TestContext.Current.CancellationToken);
        Assert.Equal(accepted, path is not null);
        if (accepted) Assert.Empty(problems);
        else Assert.Contains(where.Column, Assert.Single(problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("contactid")]
    [InlineData("grantid")]
    [InlineData("membership")]
    public async Task A_dated_grant_must_still_belong_to_the_same_contact_when_its_dates_are_read(string via)
    {
        var contact = AfterImageTests.Table("contact", ("grantid", ColumnKind.Lookup, ["grant"]));
        var many = new ManyToManyRelationship("membership", "members", "contact", "contactid", "grant", "grantid");
        var grant = AfterImageTests.Table("grant", ("contactid", ColumnKind.Lookup, ["contact"]), ("until", ColumnKind.Time, []))
            with { ManyToMany = new[] { many }.ToFrozenDictionary(item => item.Name) };
        var link = TableLink.ByName(grant, contact, via)!;
        var until = new LevelCondition("until", [(CompareOperator.GreaterThan, null)], false, "until > now");
        var path = new AccessPath("grants", Privilege.Read, [new PathLevel(link, [until], null, $"grant via {via}")]);
        var owner = Ids[0];
        var dataverse = new Connection(() => [Ids[2]])
        {
            Rows = (columns, where, most) =>
            {
                Assert.Equal(["until"], columns);
                Assert.Equal(PathReader.MostIds, most);
                return where.Key == link.Where(Equal(contact.PrimaryKey, owner)).Key
                    ? [new Row("grant", Ids[2], new Dictionary<string, object?> { ["until"] = DateTimeOffset.UtcNow.AddMinutes(5) })]
                    : [];
            },
        };
        var reader = new PathReader(dataverse, TimeProvider.System);
        async Task<int> CountAsync() => (await reader.ReadAsync(path, 1, Environment, Ids[0], DataversePurpose.Pages, TestContext.Current.CancellationToken)).Value.Count;
        Assert.Equal(1, await CountAsync());
        owner = Ids[1];
        Assert.Equal(0, await CountAsync());
        Assert.Empty(dataverse.Asked);
    }

    [Fact]
    public async Task An_environment_without_nested_joins_gets_none()
    {
        var dataverse = new Connection(() => [Ids[2]]);
        var planner = new QueryPlanner(dataverse, new Catalog());
        var nested = Related("account", "accountid", "accountid", Related("contact", "contactid", "primarycontactid", Equal("name", "x")));
        Assert.True(nested.HasNestedLinks());
        Assert.Same(nested, (await planner.FitAsync(Environment, "case", nested, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken)).Where);
        Assert.Empty(dataverse.Asked);
        planner.SetNested(Environment, isSupported: false);
        var (fitted, refusal) = await planner.FitAsync(Environment, "case", nested, 0, 0, DataversePurpose.Pages, TestContext.Current.CancellationToken);
        Assert.Null(refusal);
        Assert.False(fitted.HasNestedLinks());
        Assert.Equal(["contact"], dataverse.Asked);
        Assert.Equal(Related("account", "accountid", "accountid", Equal("primarycontactid", Ids[2])).Key, fitted.Key);
    }

    internal sealed class Catalog(TableInfo? extra = null) : ITableCatalog
    {
        private static readonly Dictionary<string, TableInfo> Tables = new[]
        {
            AfterImageTests.Table("case", ("accountid", ColumnKind.Lookup, ["account"]), ("customerid", ColumnKind.Lookup, ["account", "contact"])),
            AfterImageTests.Table("account", ("primarycontactid", ColumnKind.Lookup, ["contact"])), AfterImageTests.Table("contact"), AfterImageTests.Table("child", ("parentid", ColumnKind.Lookup, ["case"])),
        }.ToDictionary(table => table.Name);

        public ValueTask<TableInfo?> FindAsync(EnvironmentRuntime environment, string table, CancellationToken cancellationToken) =>
            new(extra?.Name == table ? extra : Tables.GetValueOrDefault(table));
    }

    /// <summary>Answers bounded queries for IDs or grant values.</summary>
    internal sealed class Connection(Func<IReadOnlyList<Guid>?> find) : IApplicationConnection
    {
        /// <summary>The tables of the questions.</summary>
        public List<string> Asked { get; } = [];

        public Task<IReadOnlyList<Guid>?> FindIdsAsync(EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken)
        {
            Asked.Add(table);
            return Task.FromResult(find());
        }

        public Func<IReadOnlyCollection<string>, RowPredicate, int, IReadOnlyList<Row>?>? Rows { get; init; }

        public Task<IReadOnlyList<Row>?> FindRowsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
            Task.FromResult(Rows is null ? throw new NotSupportedException() : Rows(columns, where, most));

        public Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
            EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ChangePage> ReadChangesAsync(EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
