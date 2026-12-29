using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>An access path of one environment, checked against its metadata. Immutable.</summary>
internal sealed class AccessPath(string name, Privilege allows, IReadOnlyList<PathLevel> levels)
{
    public string Name { get; } = name;

    public Privilege Allows { get; } = allows;

    /// <summary>From the contact to the target, never empty.</summary>
    public IReadOnlyList<PathLevel> Levels { get; } = levels;

    public TableInfo Target => Levels[^1].Link.Own;

    /// <summary>
    /// How many levels are read first, so that the rest is one query. They are kept for a while with the moment at which a grant starts or ends.
    /// </summary>
    /// <remarks>A hierarchy needs it, because its operators take only IDs. So does a date of the first level, which holds the grants of the contact.</remarks>
    public int LevelsReadFirst()
    {
        for (var i = Levels.Count; i > 0; i--)
        {
            if (Levels[i - 1].Hierarchy is not null) return i;
        }

        return Levels.Count > 1 && Levels[0].DependsOnTime ? 1 : 0;
    }
}

/// <summary>One step of a path.</summary>
/// <param name="Link">From the table of this level up to the one before.</param>
/// <param name="Where">All must hold for the row.</param>
/// <param name="Hierarchy">Lookup of the hierarchy when the rows below count as well.</param>
/// <param name="Text">For explanations, such as <c>smp_access via smp_contactid</c>.</param>
internal sealed record PathLevel(TableLink Link, IReadOnlyList<LevelCondition> Where, string? Hierarchy, string Text)
{
    public bool DependsOnTime => Where.Any(condition => condition.DependsOnTime);

    /// <summary>The rows that belong to a row of the level before.</summary>
    public RowPredicate After(RowPredicate before, DateTimeOffset now) => RowPredicate.AllOf([Link.Where(before), .. Where.Select(condition => condition.At(now))]);
}

/// <summary>Comparisons of one column with "or", in the type of the column.</summary>
/// <param name="Column">The column.</param>
/// <param name="Alternatives">A value null stands for the time of the decision.</param>
/// <param name="IsDate">The column holds a date without a time.</param>
/// <param name="Text">As configured.</param>
internal sealed record LevelCondition(string Column, IReadOnlyList<(CompareOperator Operator, IReadOnlyList<object>? Values)> Alternatives, bool IsDate, string Text)
{
    public bool DependsOnTime => Alternatives.Any(alternative => alternative.Values is null);

    public RowPredicate At(DateTimeOffset now) => RowPredicate.AnyOf(Alternatives.Select(alternative => Compare(alternative.Operator, alternative.Values ?? [Moment(now)])));

    public bool Holds(object? value, DateTimeOffset now) => Alternatives.Any(alternative =>
        LocalCompare.Holds(Compare(alternative.Operator, alternative.Values ?? [Moment(now)]), value));

    /// <summary>
    /// The next moment at which the answer for this value can change. The border belongs to one side or the other, depending on the operator, so the
    /// moment after it counts too.
    /// </summary>
    public DateTimeOffset? NextChange(object? value, DateTimeOffset now)
    {
        if (!DependsOnTime) return null;
        var (at, after) = value switch
        {
            DateTimeOffset time when time < DateTimeOffset.MaxValue => (time, time.AddTicks(1)),
            DateOnly date when date < DateOnly.MaxValue => (Midnight(date), Midnight(date.AddDays(1))),
            _ => (DateTimeOffset.MinValue, DateTimeOffset.MinValue),
        };
        return at > now ? at : after > now ? after : null;
    }

    private static RowPredicate.Compare Compare(CompareOperator @operator, IReadOnlyList<object> values, string column) => new(column, @operator, values);

    private RowPredicate.Compare Compare(CompareOperator @operator, IReadOnlyList<object> values) => Compare(@operator, values, Column);

    private object Moment(DateTimeOffset now) => IsDate ? DateOnly.FromDateTime(now.UtcDateTime) : now.ToUniversalTime();

    private static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}

/// <summary>Checks configured paths against the metadata.</summary>
internal static class AccessPathCompiler
{
    /// <summary>The path, or null with a reason in <paramref name="problems"/>.</summary>
    public static async Task<AccessPath?> CompileAsync(ITableCatalog catalog, EnvironmentRuntime environment, AccessPathSettings settings, List<string> problems, CancellationToken cancellationToken)
    {
        var before = problems.Count;
        if (await catalog.FindAsync(environment, "contact", cancellationToken) is not { } up)
        {
            problems.Add("The table 'contact' cannot be read.");
            return null;
        }

        var levels = new List<PathLevel>();
        for (var i = 0; i < settings.Steps.Count; i++)
        {
            var step = settings.Steps[i];
            var label = $"{settings.Path}:Steps:{i}";
            if (await catalog.FindAsync(environment, step.To, cancellationToken) is not { } own)
            {
                problems.Add($"{label}:To: the table '{step.To}' does not exist.");
                return null;
            }

            if (TableLink.ByName(own, up, step.Via) is not { } link)
            {
                problems.Add($"{label}:Via: '{step.Via}' is no lookup between '{up.Name}' and '{own.Name}' and no many-to-many relationship of these two, or it could be read in both directions.");
                return null;
            }

            var where = new List<LevelCondition>();
            foreach (var condition in step.Where)
            {
                if (Condition(own, condition, $"{label}:Where", problems) is { } compiled) where.Add(compiled);
            }

            var hierarchy = step.IncludeDescendants ? HierarchyOf(own) : null;
            if (step.IncludeDescendants && hierarchy is null) problems.Add($"{label}:IncludeDescendants: the table '{own.Name}' has no hierarchy.");
            levels.Add(new PathLevel(link, where, hierarchy, $"{own.Name} via {step.Via}"));
            up = own;
        }

        if (problems.Count > before) return null;
        var path = new AccessPath(settings.Name, settings.Allows, levels);
        var links = levels.Aggregate(RowPredicate.Equal("contactid", Guid.Empty), (predicate, level) => level.After(predicate, DateTimeOffset.UnixEpoch)).CountLinks();
        // Whatever could be read first, so that the size of a path does not depend on its data.
        if (links <= QueryWriter.MostLinks) return path;
        problems.Add($"{settings.Path}: the path needs {links} joins. Dataverse accepts {QueryWriter.MostLinks} in one query.");
        return null;
    }

    /// <summary>The lookup that the operators "under" and "above" follow.</summary>
    public static string? HierarchyOf(TableInfo table) =>
        table.Lookups.FirstOrDefault(link => link.IsHierarchical && link.Table == table.Name && link.ReferencedTable == table.Name)?.Column;

    /// <summary>A condition in the type of its column, or null with a reason in <paramref name="problems"/>.</summary>
    public static LevelCondition? Condition(TableInfo table, PathCondition condition, string label, List<string> problems)
    {
        if (!table.TryGetColumn(condition.Column, out var column))
        {
            problems.Add($"{label}: the table '{table.Name}' has no column '{condition.Column}'.");
            return null;
        }

        // Dataverse can omit a protected value just as it omits an empty one. Only "is null" could grant access on that basis.
        if ((!column.CanRead || column.IsSecured) && condition.Alternatives.Any(comparison => comparison.Operator is PathOperator.IsNull))
        {
            problems.Add($"{label}: 'is null' requires a readable column without column security. The value of '{table.Name}.{column.Name}' can be hidden.");
            return null;
        }

        var alternatives = new List<(CompareOperator, IReadOnlyList<object>?)>();
        foreach (var comparison in condition.Alternatives)
        {
            if (Comparison(column, comparison) is { } fitting) alternatives.Add(fitting);
            else problems.Add($"{label}: '{condition.Column} {comparison}' does not fit the type of the column ({column.Kind}).");
        }

        return new LevelCondition(condition.Column, alternatives, column.Kind is ColumnKind.Date, condition.ToString());
    }

    private static (CompareOperator, IReadOnlyList<object>?)? Comparison(ColumnInfo column, PathComparison comparison)
    {
        if (column.Kind is ColumnKind.Other) return null;
        var @operator = comparison.Operator switch
        {
            PathOperator.Equal => CompareOperator.Equal,
            PathOperator.In => CompareOperator.In,
            PathOperator.IsNull => CompareOperator.IsNull,
            PathOperator.IsNotNull => CompareOperator.IsNotNull,
            PathOperator.LessThan => CompareOperator.LessThan,
            PathOperator.LessOrEqual => CompareOperator.LessOrEqual,
            PathOperator.GreaterThan => CompareOperator.GreaterThan,
            _ => CompareOperator.GreaterOrEqual,
        };
        if (@operator is CompareOperator.IsNull or CompareOperator.IsNotNull) return (@operator, []);
        var isOrder = @operator is not (CompareOperator.Equal or CompareOperator.In);
        if (isOrder && column.Kind is not (ColumnKind.Number or ColumnKind.Decimal or ColumnKind.Time or ColumnKind.Date)) return null;
        // "Equal to now" is never what somebody means.
        if (comparison.Values.Any(value => value is PathNow)) return isOrder && column.Kind is ColumnKind.Time or ColumnKind.Date ? (@operator, null) : null;
        var values = comparison.Values.Select(value => Value(column, value)).OfType<object>().ToList();
        return values.Count == comparison.Values.Count ? (@operator, values) : null;
    }

    private static object? Value(ColumnInfo column, object value) => (column.Kind, value) switch
    {
        (ColumnKind.Text, string text) => text,
        (ColumnKind.YesNo, bool flag) => flag,
        (ColumnKind.Id, Guid id) => id,
        // With several targets the ID alone would not say which row is meant.
        (ColumnKind.Lookup, Guid id) when column.Targets.Count == 1 => id,
        (ColumnKind.Choice, decimal number) when decimal.IsInteger(number) && number is >= int.MinValue and <= int.MaxValue => (int)number,
        (ColumnKind.Number, decimal number) when decimal.IsInteger(number) && number is >= long.MinValue and <= long.MaxValue => (long)number,
        (ColumnKind.Decimal, decimal number) => number,
        (ColumnKind.Time, DateTimeOffset time) => time.ToUniversalTime(),
        (ColumnKind.Date, DateTimeOffset date) when date.UtcDateTime.TimeOfDay == TimeSpan.Zero => DateOnly.FromDateTime(date.UtcDateTime),
        _ => null,
    };
}
