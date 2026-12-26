using System.Collections.Concurrent;
using Portaqor.Configuration;
using Portaqor.Tether;
using static Portaqor.Threshold.RowPredicate;

namespace Portaqor.Threshold;

/// <summary>
/// Makes a predicate fit into one query of Dataverse. What is too large is resolved to IDs, beginning at the end of the contact, where the rows
/// are few. The result allows the same rows, or it is refused; it is never cut.
/// </summary>
internal sealed class QueryPlanner(IApplicationConnection dataverse, ITableCatalog catalog)
{
    private readonly ConcurrentDictionary<EnvironmentRuntime, bool> _nested = new();

    /// <summary>The environment accepts a link below a link inside an "or". True until a probe says something else.</summary>
    public void SetNested(EnvironmentRuntime environment, bool isSupported) => _nested[environment] = isSupported;

    /// <summary>The predicate to send, or a reason to refuse.</summary>
    /// <remarks>
    /// <c>table</c>: The rows it is about.<br/>
    /// <c>links</c>, <c>conditions</c>: What must stay free for others in the same query.
    /// </remarks>
    public async ValueTask<(RowPredicate Where, string? Refusal)> FitAsync(
        EnvironmentRuntime environment, string table, RowPredicate where, int links, int conditions, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        if (Fits(where)) return (where, null);
        var found = new ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<Guid>?>>>(StringComparer.Ordinal);
        for (var round = 0; round <= BaselineCompiler.MostLevels; round++)
        {
            if (await catalog.FindAsync(environment, table, cancellationToken) is not { } own) break;
            RowPredicate smaller;
            try
            {
                smaller = await SmallerAsync(where, own);
            }
            catch (TooManyRowsException exception)
            {
                return (Nothing, $"The rules need more than {PathReader.MostIds} rows of '{exception.Table}' in one query. A list is never cut, so it is refused.");
            }

            if (Fits(smaller)) return (smaller, null);
            if (smaller.Key == where.Key) break;
            where = smaller;
        }

        return (Nothing, $"The rules need {where.CountLinks()} joins and {where.CountConditions()} conditions for '{table}'. Dataverse accepts {QueryWriter.MostLinks} joins, and {QueryWriter.MostConditions} joins and conditions, in one query.");

        bool Fits(RowPredicate predicate) => predicate.CountLinks() <= QueryWriter.MostLinks - links && predicate.CountLinks() + predicate.CountConditions() <= QueryWriter.MostConditions - conditions - links
            && (_nested.GetValueOrDefault(environment, true) || !predicate.HasNestedLinks());

        async Task<RowPredicate> SmallerAsync(RowPredicate predicate, TableInfo own)
        {
            switch (predicate)
            {
                case And and:
                    return AllOf(await Task.WhenAll(and.Items.Select(item => SmallerAsync(item, own))));
                case Or or:
                    return AnyOf(await Task.WhenAll(or.Items.Select(item => SmallerAsync(item, own))));
                case Exists exists when await catalog.FindAsync(environment, exists.Table, cancellationToken) is { } up:
                    return await SmallerExistsAsync(exists, own, up);
                default:
                    return predicate;
            }
        }

        async Task<RowPredicate> SmallerExistsAsync(Exists exists, TableInfo own, TableInfo up)
        {
            if (exists.Where.CountLinks() > 0)
            {
                var inner = await SmallerAsync(exists.Where, up);
                if (inner.Key != exists.Where.Key) return Related(exists.Table, exists.From, exists.To, inner, exists.Through);
            }

            // Its IDs are not enough for a lookup that this table holds, unless something below it disappears with them.
            var isKey = exists.From == up.PrimaryKey;
            if (exists.Where is EveryRow || (!isKey && exists.Where.CountLinks() == 0)) return exists;
            var ids = await found.GetOrAdd($"{exists.Table}/{exists.Where.Key}", _ => new(() => dataverse.FindIdsAsync(environment, exists.Table, exists.Where, PathReader.MostIds, purpose, cancellationToken))).Value
                ?? throw new TooManyRowsException(exists.Table);
            var known = PathReader.In(up, ids);
            if (known is NoRow) return Nothing;
            if (exists.Through is { } through) return Related(through.Table, through.From, exists.To, known.ReadFrom(up.PrimaryKey, through.To)!);
            // A lookup to several tables keeps the name of the table.
            var isOnly = exists.To == own.PrimaryKey || (own.TryGetColumn(exists.To, out var column) && column.Targets.Count == 1);
            return isKey && isOnly ? known.ReadFrom(up.PrimaryKey, exists.To)! : Related(exists.Table, exists.From, exists.To, known);
        }
    }

    private sealed class TooManyRowsException(string table) : Exception
    {
        public string Table { get; } = table;
    }
}
