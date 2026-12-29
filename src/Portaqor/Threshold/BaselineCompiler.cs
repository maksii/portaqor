using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>Turns the table permissions of a contact into a predicate.</summary>
internal sealed class BaselineCompiler(ITableCatalog catalog, RecordFilterParser parser)
{
    /// <summary>Real sites have chains of 11 levels.</summary>
    public const int MostLevels = 16;

    // A real table has hundreds of relationships. The metadata does not change while the service runs, so each one is searched for only once.
    private readonly ConcurrentDictionary<(EnvironmentRuntime, string Own, string Up, string Relationship), TableLink> _links = new();

    /// <summary>The rows of a table for one privilege. No permission means no row. With a fault, a permission cannot be decided and nothing is given.</summary>
    /// <remarks><c>mappedUser</c>: The user that stands for the contact on a site with enhanced authorization, which a Custom permission may name.</remarks>
    public async ValueTask<(RowPredicate Rows, string? Fault)> CompileAsync(
        SiteModel site, Guid contactId, Guid? parentAccount, FrozenSet<Guid> roles, string table, Privilege privilege, Guid? mappedUser, CancellationToken cancellationToken)
    {
        List<RowPredicate>? parts = null;
        foreach (var permission in site.On(table))
        {
            if (!permission.Privileges.HasFlag(privilege) || Chain(site, permission, roles, explain: false).Chain is not { } chain) continue;
            var (where, fault) = await OneAsync(site, chain, contactId, parentAccount, mappedUser, cancellationToken);
            if (fault is not null) return (RowPredicate.Nothing, fault);
            if (where is not RowPredicate.NoRow) (parts ??= []).Add(where);
        }

        return (parts is null ? RowPredicate.Nothing : RowPredicate.AnyOf(parts), null);
    }

    /// <summary>Whether a permission with Global access gives the contact the privilege.</summary>
    public static bool HasGlobal(SiteModel site, FrozenSet<Guid> roles, string table, Privilege privilege) =>
        site.On(table).Any(permission => permission.Scope is PermissionScope.Global && permission.Privileges.HasFlag(privilege) && Chain(site, permission, roles, explain: false).Chain is not null);

    /// <summary>The rows that one permission gives, with the chain of <see cref="Chain"/>.</summary>
    /// <remarks>
    /// A permission with Custom access gives rows only on a site with enhanced authorization, and by its own stored query. The record filter that the
    /// portal generated may still hold a part of a permission that is gone, so it never decides alone which rows a Custom permission gives.
    /// </remarks>
    public async ValueTask<(RowPredicate Rows, string? Fault)> OneAsync(
        SiteModel site, IReadOnlyList<TablePermission> chain, Guid contactId, Guid? parentAccount, Guid? mappedUser, CancellationToken cancellationToken)
    {
        var environment = site.Site.Environment;
        var root = chain[^1];
        if (await catalog.FindAsync(environment, root.Table, cancellationToken) is not { } up) return (RowPredicate.Nothing, null);
        RowPredicate where;
        if (root.Scope is PermissionScope.Custom && site.Site.Model is PermissionModel.Enhanced && mappedUser is { } user)
        {
            var (own, fault) = await parser.ParseAsync(environment, up, user, root.Query, cancellationToken);
            // A query without a condition would let the filter alone decide.
            if (own is null or RowPredicate.EveryRow)
                return (RowPredicate.Nothing, $"The query of the Custom permission '{root.Name}' cannot be used: {fault ?? "it has no condition."}");
            where = own;
        }
        else
            where = root.Scope switch
            {
                PermissionScope.Global => RowPredicate.Everything,
                PermissionScope.Self => RowPredicate.Equal(up.PrimaryKey, contactId),
                PermissionScope.Contact => await JoinAsync(environment, up, "contact", root.Relationship, contactId, cancellationToken),
                PermissionScope.Account when parentAccount is { } account => await JoinAsync(environment, up, "account", root.Relationship, account, cancellationToken),
                _ => RowPredicate.Nothing,
            };

        for (var i = chain.Count - 2; i >= 0 && where is not RowPredicate.NoRow; i--)
        {
            if (await catalog.FindAsync(environment, chain[i].Table, cancellationToken) is not { } own) return (RowPredicate.Nothing, null);
            where = Link(environment, own, up, chain[i].Relationship)?.Where(where) ?? RowPredicate.Nothing;
            up = own;
        }

        return (where, null);
    }

    internal sealed record PermissionPath(IReadOnlyList<TablePermission>? Levels, ImmutableArray<TablePermission> RoleChecks, string? Fault);

    /// <summary>
    /// The leaf supplies the privilege. The first permission that is not Parent supplies the scope and web roles.
    /// Each level must be active and supported. A site may additionally require a matching role on each
    /// child with stored role links. Such a link can never replace a role on the root.
    /// </summary>
    public static (IReadOnlyList<TablePermission>? Chain, string? Reason) Chain(SiteModel site, TablePermission leaf, FrozenSet<Guid> roles, bool explain = true)
    {
        var path = site.PathOf(leaf);
        foreach (var level in path.RoleChecks)
        {
            if (!HasRole(roles, level.Roles)) return (null, explain ? $"The contact has no web role of '{level.Name}'." : null);
        }
        return (path.Levels, path.Fault);
    }

    private static bool HasRole(FrozenSet<Guid> roles, FrozenSet<Guid> required)
    {
        // Iterate the smaller set directly to avoid boxing an enumerator for every level.
        if (roles.Count < required.Count) (roles, required) = (required, roles);
        foreach (var id in required)
        {
            if (roles.Contains(id)) return true;
        }
        return false;
    }

    internal static PermissionPath Trace(SiteModel site, TablePermission leaf)
    {
        if (leaf is { Counts: true, Scope: not PermissionScope.Parent }) return new([leaf], [leaf], null);

        var chain = new List<TablePermission>(4);
        List<TablePermission> checks = [];
        for (var current = leaf; ;)
        {
            if (ChainFault(chain, current) is { } fault) return new(null, [.. checks], fault);
            var isRoot = current.Scope is not PermissionScope.Parent;
            if (isRoot || (site.Site.Settings.RequireChildPermissionRoles && current.Roles.Count > 0)) checks.Add(current);
            chain.Add(current);
            if (isRoot) return new(chain.AsReadOnly(), [.. checks], null);
            if (current.Parent is not { } id || !site.Permissions.TryGetValue(id, out var parent))
                return new(null, [.. checks], $"The parent of '{current.Name}' does not exist on this site.");
            current = parent;
        }
    }

    private static string? ChainFault(List<TablePermission> chain, TablePermission current)
    {
        if (!current.Counts) return $"'{current.Name}' is {(current.IsActive ? "ignored: " + current.Fault : "inactive")}.";
        if (chain.Contains(current)) return "The parents form a circle.";
        return chain.Count == MostLevels ? $"It has more than {MostLevels} levels." : null;
    }

    private async ValueTask<RowPredicate> JoinAsync(EnvironmentRuntime environment, TableInfo own, string table, string? relationship, Guid id, CancellationToken cancellationToken) =>
        await catalog.FindAsync(environment, table, cancellationToken) is { } up && Link(environment, own, up, relationship) is { } link
            ? link.Where(RowPredicate.Equal(up.PrimaryKey, id))
            : RowPredicate.Nothing;

    /// <summary>
    /// Columns and relationships that decide which rows this permission gives: a change of one of them can move a row into or out of it. With the
    /// table that holds them. Those of its parents belong to the parents.
    /// </summary>
    public async ValueTask<IReadOnlyList<(string Table, string Name)>> SourcesAsync(SiteModel site, TablePermission permission, CancellationToken cancellationToken)
    {
        if (permission.Scope is PermissionScope.Custom) return [.. (permission.QueryColumns ?? []).Select(column => (permission.Table, column))];
        if (Upper(site, permission) is not { } upper) return [];
        var environment = site.Site.Environment;
        return await catalog.FindAsync(environment, permission.Table, cancellationToken) is { } own && await catalog.FindAsync(environment, upper, cancellationToken) is { } up
            && Link(environment, own, up, permission.Relationship) is { } link ? [link.Source] : [];
    }

    /// <summary>The two tables whose metadata <see cref="SourcesAsync"/> needs, or none.</summary>
    public static IEnumerable<string> TablesOfSources(SiteModel site, TablePermission permission) => Upper(site, permission) is { } upper ? [permission.Table, upper] : [];

    /// <summary>The tables of all chains that reach a table, for every role.</summary>
    public static IEnumerable<string> TablesOfChains(SiteModel site, string table)
    {
        foreach (var leaf in site.On(table))
        {
            var seen = new HashSet<Guid>();
            for (var current = leaf; current is { Counts: true } && seen.Count < MostLevels && seen.Add(current.Id);)
            {
                yield return current.Table;
                if (Upper(site, current) is not { } upper) break;
                yield return upper;
                current = current is { Scope: PermissionScope.Parent, Parent: { } id } ? site.Permissions.GetValueOrDefault(id) : null;
            }
        }
    }

    /// <summary>The table that a relationship of this permission leads to, or null.</summary>
    private static string? Upper(SiteModel site, TablePermission permission) => permission.Scope switch
    {
        PermissionScope.Contact => "contact",
        PermissionScope.Account => "account",
        PermissionScope.Parent when permission.Parent is { } id => site.Permissions.GetValueOrDefault(id)?.Table is { Length: > 0 } table ? table : null,
        _ => null,
    };

    /// <summary>Null when the relationship does not exist between the two tables.</summary>
    public TableLink? Link(EnvironmentRuntime environment, TableInfo own, TableInfo up, string? relationship)
    {
        if (relationship is null) return null;
        if (_links.TryGetValue((environment, own.Name, up.Name, relationship), out var known)) return known;
        if (TableLink.ByRelationship(own, up, relationship) is not { } link) return null;
        return _links.GetOrAdd((environment, own.Name, up.Name, relationship), link);
    }
}
