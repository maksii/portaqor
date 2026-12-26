using Portaqor;
using Sample.Cases;

namespace Sample.Desk;

/// <summary>
/// The cases of the accounts that a row of <c>smp_access</c> names, with all accounts below them. Table permissions give these contacts no case: an
/// access path does, from the settings. The paths say which roles of the rows count and for how long.
/// </summary>
/// <remarks>
/// Only for one portal, because the role is one of that portal, and a portal with enhanced authorization cannot combine a path with what Dataverse decides.
/// </remarks>
public static class DeskModule
{
    public const string Site = "partners";
    private const string Role = "Partner Desk";

    /// <summary>The paths of <c>Portaqor:AccessPaths</c> that the rules name.</summary>
    public const string ReadPath = "desk-read", ManagePath = "desk-manage";

    public static void Register(PortaqorBuilder p)
    {
        var read = Rule.All(Rule.Roles(Role), Rule.Path(ReadPath));
        var manage = Rule.All(Rule.Roles(Role), Rule.Path(ManagePath));

        p.Operation<CaseSearch, Page<CaseLine>>("desk.cases").OnList("smp_case").Allow(read).Reads("smp_number", "smp_title", "statuscode").ReadOnly().OnSites(Site)
            .Handle((context, input, cancellationToken) =>
            {
                var query = FetchQuery.From("smp_case").Select("smp_number", "smp_title", "statuscode").OrderBy("smp_number");
                if (input.Search.Length > 0) query = query.Where("smp_title", Comparison.Contains, input.Search);
                return context.List.QueryAsync<CaseLine>(query, new PageRequest(input.Page, 25), cancellationToken);
            });

        p.Operation<CaseId, CaseDetail>("desk.case").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(read)
            .Reads("smp_number", "smp_title", "smp_description", "statuscode").ReadOnly().OnSites(Site)
            .Handle((context, _, cancellationToken) => context.Record.ReadAsync<CaseDetail>(cancellationToken));

        p.Operation<CaseChange, None>("desk.update").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(manage)
            .Writes("smp_title", "smp_description").ExpectsVersion(input => input.Version).OnSites(Site)
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.UpdateAsync(new { smp_title = input.Title, smp_description = input.Description }, cancellationToken);
                await context.Live.ChangedAsync("case", input.CaseId, cancellationToken);
                return None.Value;
            });
    }
}
