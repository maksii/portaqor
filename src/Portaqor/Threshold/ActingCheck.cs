using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// On a site with <c>ActAs: PortalUser</c> Portaqor acts as the user of the contact, so both application users need the two privileges for that. Without
/// them every call that the baseline decides is refused, so the start says it.
/// </summary>
internal sealed class ActingCheck(IApplicationConnection dataverse, Registrations registrations) : IEnvironmentCheck
{
    private static readonly string[] Needed = ["prvActOnBehalfOfAnotherUser", "prvPortalApplication"];

    public int Order => 55;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        if (!environment.Sites.Any(site => site.ActAs is ActAs.PortalUser)) return;
        if (!RuleOnRows.Registered(registrations, environment).Any(entry => entry.Data.Table is not null && entry.Data.Rule.Contains<BaselineRule>())) return;
        try
        {
            var identity = await dataverse.WhoAmIAsync(environment, cancellationToken);
            foreach (var (user, purpose) in new[] { (identity.PagesUserId, "pages"), (identity.JobsUserId, "jobs") }.DistinctBy(entry => entry.Item1))
            {
                var missing = await MissingAsync(environment, user, cancellationToken);
                if (missing.Count > 0) report.Warning($"The application user for {purpose} lacks {string.Join(" and ", missing)}. {DataverseProblem.ActingRefused}");
            }
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            report.Warning($"Whether the application users may act as the users of contacts cannot be read: {exception.Message}");
        }
    }

    private async Task<IReadOnlyCollection<string>> MissingAsync(EnvironmentRuntime environment, Guid user, CancellationToken cancellationToken)
    {
        // Two questions, because a join below a join inside an "or" does not work everywhere.
        RowPredicate[] ways =
        [
            RowPredicate.Related("systemuser", "systemuserid", "roleid", RowPredicate.Equal("systemuserid", user), new Intersect("systemuserroles", "roleid", "systemuserid")),
            RowPredicate.Related("teammembership", "teamid", "roleid", RowPredicate.Equal("systemuserid", user), new Intersect("teamroles", "roleid", "teamid")),
        ];
        var missing = new HashSet<string>(Needed, StringComparer.OrdinalIgnoreCase);
        foreach (var way in ways)
        {
            foreach (var role in await dataverse.FindIdsAsync(environment, "role", way, 500, DataversePurpose.Pages, cancellationToken) ?? [])
            {
                if (missing.Count == 0) return missing;
                foreach (var privilege in await dataverse.ReadRolePrivilegesAsync(environment, role, DataversePurpose.Pages, cancellationToken)) missing.Remove(privilege.Name);
            }
        }

        return missing;
    }
}
