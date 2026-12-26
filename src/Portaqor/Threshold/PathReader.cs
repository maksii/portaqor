using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>What the first levels of a path give a contact.</summary>
/// <param name="Scope">Rows of the last level that was read. Nothing when there is none.</param>
/// <param name="Count">How many rows.</param>
/// <param name="Refusal">Why the path is refused although there may be rows: there are too many.</param>
/// <param name="Before">Rows of the level before the last one that was read: the contact, when only one was read. Nothing when a level before it gave no row.</param>
/// <param name="Reached">Rows of the last level that was read, the ones in <paramref name="Scope"/>.</param>
internal sealed record PathGrants(RowPredicate Scope, int Count, string? Refusal = null, IReadOnlyCollection<Guid>? Before = null, IReadOnlyCollection<Guid>? Reached = null);

/// <summary>
/// Reads the levels of a path one after the other as the application user. All conditions are asked about the same row, so the role of a grant stays
/// with the scope of the same grant.
/// </summary>
internal sealed class PathReader(IApplicationConnection dataverse, TimeProvider time)
{
    /// <summary>IDs in one condition. With more the path is refused, and never a part of the rows used.</summary>
    public const int MostIds = QueryWriter.MostValues;

    public async Task<Fact<PathGrants>> ReadAsync(
        AccessPath path, int levels, EnvironmentRuntime environment, Guid contactId, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<Guid>? ids = [contactId];
        IReadOnlyCollection<Guid>? before = null;
        DateTimeOffset? notAfter = null;
        for (var i = 0; i < levels; i++)
        {
            var level = path.Levels[i];
            var table = level.Link.Own;
            if (i == levels - 1) before = ids;
            RowPredicate[] always = [.. level.Where.Where(condition => !condition.DependsOnTime).Select(condition => condition.At(default))];
            ids = await dataverse.FindIdsAsync(environment, table.Name, RowPredicate.AllOf([level.Link.Where(In(level.Link.Up, ids)), .. always]), MostIds, purpose, cancellationToken);
            if (ids is { Count: > 0 } && level.DependsOnTime) (ids, notAfter) = await ValidNowAsync(level, environment, ids, notAfter, purpose, cancellationToken);
            if (ids is { Count: > 0 } && level.Hierarchy is not null) ids = await dataverse.FindWithDescendantsAsync(environment, table.Name, ids, MostIds, purpose, cancellationToken);
            if (ids is null)
            {
                return new(new PathGrants(RowPredicate.Nothing, MostIds, $"The path '{path.Name}' leads this contact to more than {MostIds} rows of '{table.Name}'. A list is never cut, so it is refused."), notAfter);
            }

            // Without a row of the last level a new one can still belong to a row of the level before.
            if (ids.Count == 0) return new(new PathGrants(RowPredicate.Nothing, 0, Before: before, Reached: []), notAfter);
        }

        return new(new PathGrants(In(path.Levels[levels - 1].Link.Own, ids), ids.Count, Before: before, Reached: ids), notAfter);
    }

    public static RowPredicate In(TableInfo table, IReadOnlyCollection<Guid> ids) => RowPredicate.In(table.PrimaryKey, [.. ids.Select(id => (object)id)]);

    /// <summary>
    /// Judges the dates here, also those of grants that start later, because they end the entry. All conditions are judged again with them: between
    /// the two requests somebody can have changed role and dates of a grant, and that mixture never existed.
    /// </summary>
    private async Task<(IReadOnlyCollection<Guid> Ids, DateTimeOffset? NotAfter)> ValidNowAsync(
        PathLevel level, EnvironmentRuntime environment, IReadOnlyCollection<Guid> ids, DateTimeOffset? notAfter, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var table = level.Link.Own;
        var query = FetchQuery.From(table.Name).Select([table.PrimaryKey, .. level.Where.Select(condition => condition.Column)]).Where(table.PrimaryKey, Comparison.In, [.. ids.Select(id => (object)id)]);
        var now = time.GetUtcNow();
        var valid = new List<Guid>();
        foreach (var row in await dataverse.QueryAsync(environment, query, purpose, cancellationToken))
        {
            if (level.Where.All(condition => condition.Holds(row.Values[condition.Column], now))) valid.Add(row.Id);
            foreach (var condition in level.Where)
            {
                if (condition.NextChange(row.Values[condition.Column], now) is { } change && (notAfter is null || change < notAfter)) notAfter = change;
            }
        }

        return (valid, notAfter);
    }
}
