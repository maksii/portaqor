using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// How rows of one table (<see cref="Own"/>) belong to rows of another (<see cref="Up"/>). Permissions and access paths both use it, so both read
/// a relationship in the same way.
/// </summary>
internal sealed record TableLink
{
    private readonly string? _ownColumn;
    private readonly string? _upColumn;
    private readonly Intersect? _through;

    private TableLink(TableInfo own, TableInfo up, string? ownColumn, string? upColumn, Intersect? through)
    {
        Own = own;
        Up = up;
        _ownColumn = ownColumn;
        _upColumn = upColumn;
        _through = through;
    }

    public TableInfo Own { get; }

    public TableInfo Up { get; }

    /// <summary>The lookup of <see cref="Own"/> that decides alone: it can point only to <see cref="Up"/>. Null for every other form.</summary>
    public string? OnlyLookup => _ownColumn is { } column && HasOneTarget(column) ? column : null;

    /// <summary>The lookup of a new row that this link needs. Null when the link is not a lookup of the row itself.</summary>
    public string? Lookup => _ownColumn;

    public bool IsManyToMany => _through is not null;

    /// <summary>The lookup, with the table that holds it, or the many-to-many relationship. For access columns.</summary>
    public (string Table, string Name) Source { get; private init; }

    /// <summary>The relationship with this schema name between the two tables, or null (<c>Join</c>).</summary>
    public static TableLink? ByRelationship(TableInfo own, TableInfo up, string? relationship)
    {
        if (relationship is null) return null;
        foreach (var link in own.Lookups.Concat(up.Lookups).Where(link => link.Name == relationship))
        {
            // For one table on both ends only this direction counts: the row holds the lookup.
            if (link.Table == own.Name && link.ReferencedTable == up.Name && link.ReferencedColumn == up.PrimaryKey) return Down(own, up, link.Column);
        }

        foreach (var link in own.Lookups.Concat(up.Lookups).Where(link => link.Name == relationship))
        {
            if (link.Table == up.Name && link.ReferencedTable == own.Name && link.ReferencedColumn == own.PrimaryKey) return UpHolds(own, up, link.Column);
        }

        return own.ManyToMany.TryGetValue(relationship, out var many) ? ByIntersect(own, up, many) : null;
    }

    /// <summary>
    /// The step of an access path: a lookup column on either table, or the name of a many-to-many relationship. Null when nothing or more than
    /// one thing fits.
    /// </summary>
    public static TableLink? ByName(TableInfo own, TableInfo up, string via)
    {
        var down = Points(own, via, up);
        var above = Points(up, via, own);
        if (down && above) return null;
        if (down) return Down(own, up, via);
        if (above) return UpHolds(own, up, via);
        return own.ManyToMany.TryGetValue(via, out var many) ? ByIntersect(own, up, many) : null;
    }

    /// <summary>The rows of <see cref="Own"/> that belong to a row of <see cref="Up"/> with <paramref name="up"/>.</summary>
    /// <remarks>
    /// A lookup that <see cref="Up"/> holds is compared by ID only. Dataverse has no condition for the table of such a lookup, and an ID that
    /// exists in two tables would have to be made on purpose, with rights that no contact has.
    /// </remarks>
    public RowPredicate Where(RowPredicate up)
    {
        if (up is RowPredicate.NoRow) return RowPredicate.Nothing;
        // The table in between is left out when it is entered and left by its key. A virtual table can have a lookup to a row that is gone.
        if (_ownColumn is { } own)
            return OnlyLookup is not null && up.ReadFrom(Up.PrimaryKey, own) is { } direct ? direct : RowPredicate.Related(Up.Name, Up.PrimaryKey, own, up);
        if (_upColumn is { } column) return RowPredicate.Related(Up.Name, column, Own.PrimaryKey, up);
        var through = _through!;
        if (up is RowPredicate.EveryRow) return RowPredicate.Related(through.Table, through.From, Own.PrimaryKey, RowPredicate.Everything);
        return !Up.IsVirtual && up.ReadFrom(Up.PrimaryKey, through.To) is { } short_
            ? RowPredicate.Related(through.Table, through.From, Own.PrimaryKey, short_)
            : RowPredicate.Related(Up.Name, Up.PrimaryKey, Own.PrimaryKey, up, through);
    }

    private static bool Points(TableInfo from, string column, TableInfo to) =>
        from.TryGetColumn(column, out var info) && info.Kind is ColumnKind.Lookup && info.Targets.Contains(to.Name);

    private static TableLink Down(TableInfo own, TableInfo up, string column) => new(own, up, column, null, null) { Source = (own.Name, column) };

    private static TableLink UpHolds(TableInfo own, TableInfo up, string column) => new(own, up, null, column, null) { Source = (up.Name, column) };

    // With the same table on both ends nobody can say which row is the upper one.
    private static TableLink? ByIntersect(TableInfo own, TableInfo up, ManyToManyRelationship many) => (own.Name, up.Name) switch
    {
        var (first, second) when first == second => null,
        var (first, second) when many.FirstTable == first && many.SecondTable == second => new(own, up, null, null, new Intersect(many.Table, many.FirstColumn, many.SecondColumn)) { Source = (first, many.Name) },
        var (first, second) when many.SecondTable == first && many.FirstTable == second => new(own, up, null, null, new Intersect(many.Table, many.SecondColumn, many.FirstColumn)) { Source = (first, many.Name) },
        _ => null,
    };

    private bool HasOneTarget(string column) => !Up.IsVirtual && Own.TryGetColumn(column, out var info) && info.Targets.Count == 1;
}
