using System.Collections.Frozen;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Tether;

/// <summary>A query that fits the metadata and the rules, and how its rows are read.</summary>
internal sealed record QueryPlan(FetchTable Query, TableInfo Table, RowShape Shape);

/// <summary>For whom a query is.</summary>
internal enum QueryUse
{
    /// <summary>A registration: only declared columns.</summary>
    Declared,

    /// <summary>Consumer code with all rights of the application user: everything except the columns for signing in to the portal.</summary>
    Application,

    /// <summary>Portaqor itself.</summary>
    Internal,
}

/// <summary>
/// Compares a query with the metadata and with the declared columns: every selected, sorted and filtered column, and every join. A column
/// that nobody declared is a mistake of the handler, so it throws <see cref="InvalidOperationException"/>. Singleton, safe for concurrent use.
/// </summary>
internal sealed class QueryCompiler(ITableCatalog catalog)
{
    /// <summary>A plan for some columns of one table.</summary>
    public Task<QueryPlan> CompileAsync(
        EnvironmentRuntime environment, string table, IEnumerable<string> columns, QueryUse use, DataRules? rules, CancellationToken cancellationToken) =>
        CompileAsync(environment, FetchTable.Named(table) with { Columns = [.. columns] }, use, rules, cancellationToken);

    /// <param name="environment">The environment.</param>
    /// <param name="query">The query.</param>
    /// <param name="use">For whom it is.</param>
    /// <param name="rules">Null for a query without a registration. With other uses than <see cref="QueryUse.Declared"/> it only decides about labels.</param>
    /// <param name="cancellationToken">Ends the wait for metadata.</param>
    public async Task<QueryPlan> CompileAsync(EnvironmentRuntime environment, FetchTable query, QueryUse use, DataRules? rules, CancellationToken cancellationToken)
    {
        if (use is QueryUse.Declared && rules is null) throw new InvalidOperationException("Declared columns need the rules of a registration.");
        var tables = new Dictionary<string, TableInfo>(StringComparer.Ordinal);
        foreach (var name in Names(query).Distinct(StringComparer.Ordinal)) tables[name] = await FindAsync(name);
        var check = new Check(tables, use, rules, query);
        check.Table(query, null);
        var shape = new RowShape(tables[query.Name]);
        foreach (var (table, alias) in Returned(query, null))
        {
            foreach (var column in table.Columns)
            {
                var info = tables[table.Name].Columns[column];
                shape.Add(info, alias, info.Kind is ColumnKind.Lookup ? await NamedAsync(info) : null);
            }
        }

        return new QueryPlan(query, tables[query.Name], shape);

        async ValueTask<TableInfo> FindAsync(string name) => await catalog.FindAsync(environment, name, cancellationToken)
            ?? throw new InvalidOperationException($"Dataverse '{environment.Name}' has no table '{name}'.");

        // The tables whose rows this lookup may name.
        async ValueTask<FrozenSet<string>?> NamedAsync(ColumnInfo column)
        {
            if (use is QueryUse.Application) return null;
            if (use is QueryUse.Internal && rules is null) return [];
            var named = new List<string>();
            foreach (var target in column.Targets)
            {
                if (rules!.ReadsFrom.TryGetValue(target, out var declared) && declared.Contains((await FindAsync(target)).PrimaryName)) named.Add(target);
            }

            return named.ToFrozenSet(StringComparer.Ordinal);
        }
    }

    private static IEnumerable<string> Names(FetchTable table) => [table.Name, .. table.Links.SelectMany(Names), .. table.Filters.SelectMany(InFilter)];

    private static IEnumerable<string> InFilter(FetchFilter filter) => [.. filter.Links.SelectMany(Names), .. filter.Filters.SelectMany(InFilter)];

    /// <summary>The tables whose columns come back. Those inside filters return none.</summary>
    private static IEnumerable<(FetchTable Table, string? Alias)> Returned(FetchTable table, string? alias) =>
        [(table, alias), .. table.Links.SelectMany(link => Returned(link, link.Alias))];

    private sealed class Check(Dictionary<string, TableInfo> tables, QueryUse use, DataRules? rules, FetchTable main)
    {
        private readonly Dictionary<string, FetchTable> _aliases = Returned(main, null).Where(item => item.Alias is not null).ToDictionary(item => item.Alias!, item => item.Table, StringComparer.Ordinal);

        public void Table(FetchTable table, FetchTable? around)
        {
            if (around is not null) Join(table, around);
            foreach (var column in table.Columns)
            {
                Column(table, column);
                if (!tables[table.Name].Columns[column].CanRead) throw new InvalidOperationException($"The column '{column}' of '{table.Name}' cannot be read.");
            }

            foreach (var order in table.Orders) Column(Named(order.Alias) ?? table, order.Column);
            foreach (var filter in table.Filters) Filter(filter, table);
            foreach (var link in table.Links) Table(link, table);
        }

        private void Filter(FetchFilter filter, FetchTable table)
        {
            foreach (var condition in filter.Conditions) Column(Named(condition.Alias) ?? table, condition.Column);
            foreach (var inner in filter.Filters) Filter(inner, table);
            foreach (var link in filter.Links) Table(link, table);
        }

        private FetchTable? Named(string? alias) => alias is null ? null
            : _aliases.TryGetValue(alias, out var table) ? table
            : throw new InvalidOperationException($"No joined table has the alias '{alias}'.");

        private void Column(FetchTable table, string column)
        {
            var info = tables[table.Name];
            if (!info.TryGetColumn(column, out var found)) throw new InvalidOperationException($"The table '{table.Name}' has no column '{column}'.");
            if (use is QueryUse.Internal) return;
            if (ProtectedNames.IsSecretColumn(table.Name, column)) throw new InvalidOperationException($"The column '{column}' of '{table.Name}' is never read.");
            if (found.Kind is ColumnKind.Other) throw new InvalidOperationException($"The column '{column}' of '{table.Name}' cannot be used in a query.");
            if (use is QueryUse.Declared && !IsDeclared(table, column, info))
                throw new InvalidOperationException($"{rules!.Label} does not declare the column '{column}' of '{table.Name}'. Add it to {(table == main ? "Reads" : "ReadsFrom")}.");
        }

        private bool IsDeclared(FetchTable table, string column, TableInfo info) =>
            table == main ? column == info.PrimaryKey || rules!.Reads.Contains(column)
                : rules!.ReadsFrom.TryGetValue(table.Name, out var declared) && declared.Contains(column);

        /// <summary>A pair that is no relationship would answer questions about columns that nobody declared.</summary>
        private void Join(FetchTable table, FetchTable around)
        {
            if (use is QueryUse.Internal) return;
            var (inner, outer) = (tables[table.Name], tables[around.Name]);
            if (use is QueryUse.Declared && !rules!.ReadsFrom.ContainsKey(table.Name) && !IsLinkTable(table.Name))
                throw new InvalidOperationException($"{rules.Label} does not declare the joined table '{table.Name}'. Add ReadsFrom.");
            if (!IsRelationship(inner, table.From!, outer, table.To!) && !IsRelationship(outer, table.To!, inner, table.From!))
                throw new InvalidOperationException($"'{table.Name}.{table.From}' and '{around.Name}.{table.To}' are not connected by a relationship.");
        }

        /// <summary>The hidden table of a many-to-many relationship is free when both sides are declared, but never a protected one.</summary>
        private bool IsLinkTable(string name) => !ProtectedNames.IsHiddenTable(name)
            && tables.Values.SelectMany(table => table.ManyToMany.Values)
                .Any(link => link.Table == name && IsKnown(link.FirstTable) && IsKnown(link.SecondTable));

        private bool IsKnown(string name) => name == main.Name || rules!.ReadsFrom.ContainsKey(name);

        private static bool IsRelationship(TableInfo one, string column, TableInfo other, string key) =>
            one.Lookups.Concat(other.Lookups).Any(lookup => lookup.Table == one.Name && lookup.Column == column && (
                (lookup.ReferencedTable == other.Name && lookup.ReferencedColumn == key)
                // An owner is a user or a team, and the metadata names neither.
                || (lookup.ReferencedTable == "owner" && ProtectedNames.IsStaffTable(other.Name) && key == other.PrimaryKey)))
            || other.ManyToMany.Values.Any(link => link.Table == one.Name && key == other.PrimaryKey
                && ((link.FirstTable == other.Name && link.FirstColumn == column) || (link.SecondTable == other.Name && link.SecondColumn == column)));
    }
}
