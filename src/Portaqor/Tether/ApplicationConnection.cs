using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Portaqor.Configuration;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>Questions of Portaqor itself. It writes nothing.</summary>
internal sealed class ApplicationConnection(DataverseClient client, DataverseReader reader, QueryCompiler compiler, ChangeReader changes) : IApplicationConnection
{
    private readonly ConcurrentDictionary<EnvironmentRuntime, ApplicationIdentity> _identities = new();

    public bool HasQueue(EnvironmentRuntime environment, DataversePurpose purpose) => client.Budget(environment, purpose).HasQueue(DataverseSender.InternalLane(purpose));

    public async Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken) =>
        (await QueryManyAsync(environment, [query], purpose, cancellationToken))[0];

    public async Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(
        EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        if (queries.Count == 0) return [];
        var plans = new QueryPlan?[queries.Count];
        for (var i = 0; i < queries.Count; i++)
        {
            // A list without a value finds nothing, and Dataverse would not say so.
            if (!queries[i].MatchesNothing) plans[i] = await compiler.CompileAsync(environment, queries[i].Root, QueryUse.Internal, null, cancellationToken);
        }

        var asked = plans.OfType<QueryPlan>().ToList();
        var found = asked.Count == 0 ? [] : await reader.ReadAllAsync(DataverseSender.For(environment, purpose), asked, cancellationToken);
        var next = 0;
        return [.. plans.Select(plan => plan is null ? [] : found[next++])];
    }

    public Task<IReadOnlyList<Guid>?> FindIdsAsync(
        EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        FindAsync(environment, table, [], where, most, purpose, static row => row.Id, cancellationToken);

    public Task<IReadOnlyList<Row>?> FindRowsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        FindAsync(environment, table, columns, where, most, purpose, static row => row, cancellationToken);

    public Task<Privilege?> MappedRightsAsync(
        EnvironmentRuntime environment, MappedUser user, TableInfo table, Guid id, DataversePurpose purpose, CancellationToken cancellationToken) =>
        DataverseConnection.ReadRightsAsync(client, DataverseSender.For(environment, purpose) with { ActsAs = user }, table, id, cancellationToken);

    public Task<IReadOnlyList<Row>?> FindMappedAsync(
        EnvironmentRuntime environment, MappedUser user, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        FindAsync(environment, table, [], where, most, purpose, static row => row, cancellationToken, user);

    private async Task<IReadOnlyList<T>?> FindAsync<T>(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, Func<Row, T> select, CancellationToken cancellationToken, MappedUser? user = null)
    {
        if (where is RowPredicate.NoRow) return [];
        if (where is RowPredicate.EveryRow) throw new InvalidOperationException($"All IDs of '{table}' are never read.");
        var plan = await compiler.CompileAsync(environment, table, columns, QueryUse.Internal, null, cancellationToken);
        var found = new List<T>();
        for (QueryPage? next = FirstPage(most); next is { } page;)
        {
            var result = await reader.ReadAsync(DataverseSender.For(environment, purpose) with { ActsAs = user }, plan, where, page, cancellationToken);
            found.AddRange(result.Rows.Select(select));
            if (found.Count > most) return null;
            next = result.Next;
        }

        return found;
    }

    public async Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        if (roots.Count == 0) return [];
        if (roots.Count > most) return null;
        var plan = await compiler.CompileAsync(environment, table, [], QueryUse.Internal, null, cancellationToken);
        var sender = DataverseSender.For(environment, purpose);
        var found = new HashSet<Guid>();
        foreach (var some in roots.Distinct().Chunk(QueryWriter.MostRoots))
        {
            for (QueryPage? next = FirstPage(most); next is { } page;)
            {
                var result = await reader.ReadAsync(sender, plan, page, QueryWriter.WriteHierarchy(table, plan.Table.PrimaryKey, some, page), cancellationToken);
                foreach (var row in result.Rows) found.Add(row.Id);
                if (found.Count > most) return null;
                next = result.Next;
            }
        }

        return [.. found];
    }

    public async Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        const string message = "RetrieveRolePrivilegesRole";
        DataverseAnswer answer;
        try
        {
            answer = await client.SendAsync(DataverseSender.For(environment, purpose), DataverseRequest.Get($"{message}(RoleId={roleId:D})", message), cancellationToken);
        }
        catch (PortaqorException exception) when (exception.InnerException is DataverseException { Status: HttpStatusCode.NotFound, Code: not null })
        {
            return [];
        }

        using var owned = answer;
        try
        {
            return
            [
                .. from item in answer.Json!.Value.GetProperty("RolePrivileges"u8).EnumerateArray()
                   let filter = item.TryGetProperty("RecordFilterId"u8, out var value) && value.ValueKind is JsonValueKind.String ? value.GetGuid() : Guid.Empty
                   select new RolePrivilege(item.GetProperty("PrivilegeName"u8).GetString()!, item.GetProperty("Depth"u8).GetString()!, filter == Guid.Empty ? null : filter),
            ];
        }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new PortaqorException(ErrorCode.Failed, "Dataverse sent the privileges of a role in another form than expected.", exception);
        }
    }

    public Task<ChangePage> ReadChangesAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken) =>
        changes.ReadAsync(environment, table, columns, marker, cancellationToken);

    public async Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken)
    {
        // Written out: a query of the catalog would first read the metadata of the table, behind everything that a start reads.
        var query = $"""
            <fetch count="1"><entity name="systemuser"><attribute name="systemuserid"/><filter><condition attribute="azureactivedirectoryobjectid" operator="eq" value="{objectId:D}"/><condition attribute="isdisabled" operator="eq" value="0"/></filter></entity></fetch>
            """;
        using var answer = await client.SendAsync(
            DataverseSender.ForStaff(environment), DataverseRequest.Get($"systemusers?fetchXml={Uri.EscapeDataString(query)}", "systemuser"), cancellationToken);
        return answer.Json is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("value"u8, out var rows) && rows.ValueKind is JsonValueKind.Array
            ? rows.GetArrayLength() > 0
            : throw new PortaqorException(ErrorCode.Failed, "Dataverse sent the user of a person in another form than expected.");
    }

    public async Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken)
    {
        const string message = "RetrieveAadUserRoles";
        var sender = DataverseSender.ForStaff(environment);
        var roles = new HashSet<Guid>();
        var address = $"{message}(DirectoryObjectId={objectId:D})?$select=roleid,_parentrootroleid_value";
        while (true)
        {
            DataverseAnswer answer;
            try
            {
                answer = await client.SendAsync(sender, DataverseRequest.Get(address, message), cancellationToken);
            }
            catch (PortaqorException exception) when (exception.InnerException is DataverseException { Code: DataverseProblem.UnknownDirectoryObject })
            {
                return [];
            }

            using var owned = answer;
            try
            {
                var json = answer.Json!.Value;
                foreach (var role in json.GetProperty("value"u8).EnumerateArray())
                {
                    roles.Add(role.TryGetProperty("_parentrootroleid_value"u8, out var root) && root.ValueKind is JsonValueKind.String ? root.GetGuid() : role.GetProperty("roleid"u8).GetGuid());
                }

                if (!json.TryGetProperty("@odata.nextLink"u8, out var next)) return [.. roles];
                address = $"{address.Split('?')[0]}?{DataverseClient.QueryOf(next.GetString()!)}";
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                throw new PortaqorException(ErrorCode.Failed, "Dataverse sent the roles of a person in another form than expected.", exception);
            }
        }
    }

    public async Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        if (_identities.TryGetValue(environment, out var known)) return known;
        var (pages, organization) = await client.WhoAmIAsync(environment, DataversePurpose.Pages, cancellationToken);
        var (jobs, _) = await client.WhoAmIAsync(environment, DataversePurpose.Jobs, cancellationToken);
        if (pages == jobs) client.ShareBudget(environment);
        return _identities.GetOrAdd(environment, new ApplicationIdentity(pages, jobs, organization));
    }

    public async Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var (_, organization) = await client.WhoAmIAsync(environment, DataversePurpose.Jobs, cancellationToken);
        if (_identities.TryGetValue(environment, out var known) && known.OrganizationId != organization) _identities.TryRemove(environment, out _);
        return organization;
    }

    /// <summary>One more than allowed shows that there are more.</summary>
    private static QueryPage FirstPage(int most) => new(Math.Min(most + 1, DataverseReader.FullPage));
}
