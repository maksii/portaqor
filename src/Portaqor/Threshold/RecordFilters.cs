using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>What one security role stores, by the name of the privilege. Immutable.</summary>
internal sealed record RoleGrants(IReadOnlyDictionary<string, IReadOnlyList<RoleGrant>> ByPrivilege, int Weight);

/// <param name="Depth">As Dataverse writes it.</param>
/// <param name="Filter">The stored FetchXML. Null when the depth has none, or the row cannot be read.</param>
internal sealed record RoleGrant(string Depth, string? Filter);

/// <summary>Reads the privileges of a security role with their record filters, with two requests.</summary>
internal sealed class RoleGrantReader(IApplicationConnection dataverse)
{
    public const string WithFilter = "RecordFilter";

    public const string WholeTable = "Global";

    public async Task<RoleGrants> ReadAsync(EnvironmentRuntime environment, Guid role, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var privileges = await dataverse.ReadRolePrivilegesAsync(environment, role, purpose, cancellationToken);
        var filters = privileges.Where(privilege => privilege is { Depth: WithFilter, RecordFilter: not null }).Select(privilege => (object)privilege.RecordFilter!.Value).Distinct().ToList();
        var texts = new Dictionary<Guid, string?>();
        foreach (var some in filters.Chunk(QueryWriter.MostValues))
        {
            foreach (var row in await dataverse.QueryAsync(environment, FetchQuery.From("recordfilter").Select("fetchxml").Where("recordfilterid", Comparison.In, some), purpose, cancellationToken))
                texts[row.Id] = row.Get<string>("fetchxml");
        }

        var found = privileges.GroupBy(privilege => privilege.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<RoleGrant>)[.. group.Select(privilege => new RoleGrant(privilege.Depth, privilege.RecordFilter is { } id ? texts.GetValueOrDefault(id) : null))],
            StringComparer.OrdinalIgnoreCase);
        return new RoleGrants(found, 5 + privileges.Count + (texts.Values.Sum(text => text?.Length ?? 0) / 100));
    }
}

/// <summary>
/// Which rows the portal's own security model gives a contact: the privileges of the security roles that Power Pages generated for his web roles, held by
/// the user that it made for them. With <c>ActAs: PortalUser</c> Portaqor acts as that user where one caller and one rule decide; everywhere else it
/// reads what the user holds and asks itself.
/// </summary>
internal sealed class RecordFilters(AccessFacts facts, RecordFilterParser parser)
{
    /// <summary>The rows for one privilege on a table, or why there are none. A caller with a reason is refused.</summary>
    /// <remarks>
    /// <c>everythingCounts</c>: Whether a grant without a condition counts. A portal can keep such a filter after the permission that asked for it is
    /// gone, so it counts only while the records hold an active Global permission for it.
    /// </remarks>
    /// <remarks><c>Unread</c>: A filter is there that could not be read, so nobody knows how many rows are missing.</remarks>
    public async ValueTask<(RowPredicate Where, string? Refusal, bool Unread)> ForAsync(Caller caller, TableInfo table, Privilege privilege, bool everythingCounts, CancellationToken cancellationToken)
    {
        var (mapping, user, reason) = MappedUserDirectory.Find(caller.Model!, caller.ContactId!.Value, caller.Contact);
        if (mapping is null) return (RowPredicate.Nothing, reason, false);
        var roles = caller.Roles.Select(id => caller.Model!.Roles[id].SecurityRole).OfType<Guid>().Intersect(mapping.SecurityRoles).Order().ToList();
        if (!table.Privileges.TryGetValue(privilege, out var name)) return (RowPredicate.Nothing, $"The metadata of '{table.Name}' names no privilege for {privilege}.", false);
        var grants = new List<RoleGrant>();
        foreach (var role in roles)
        {
            var known = await facts.RoleAsync(caller.Environment, role, caller.MaxAge, caller.Purpose, cancellationToken);
            if (known.Value.ByPrivilege.TryGetValue(name, out var found)) grants.AddRange(found);
        }

        if (grants.Count == 0) return (RowPredicate.Nothing, $"The security roles that Power Pages gave the mapped user have no privilege {name}.", false);
        // Every row, whatever the other roles say.
        if (everythingCounts && grants.Any(grant => grant.Depth == RoleGrantReader.WholeTable)) return (RowPredicate.Everything, null, false);

        var rows = new List<RowPredicate>(grants.Count);
        foreach (var grant in grants.Where(grant => grant.Depth != RoleGrantReader.WholeTable))
        {
            if (grant.Depth != RoleGrantReader.WithFilter) return (RowPredicate.Nothing, $"The privilege {name} has the depth '{grant.Depth}', which Portaqor does not understand.", true);
            if (grant.Filter is null) return (RowPredicate.Nothing, $"The record filter of {name} is missing or cannot be read.", true);
            var (where, fault) = await parser.ParseAsync(caller.Environment, table, user!.Id, grant.Filter, cancellationToken);
            // A part that is left out would cut a list without anybody seeing it.
            if (where is null) return (RowPredicate.Nothing, $"The record filter of {name} is not understood: {fault}", true);
            if (everythingCounts || where is not RowPredicate.EveryRow) rows.Add(where);
        }

        return rows.Count > 0 ? (RowPredicate.AnyOf(rows), null, false)
            : (RowPredicate.Nothing, $"Only a grant without a condition gives {name}, and no active Global table permission of the contact does. The portal may not have regenerated it yet.", false);
    }
}
