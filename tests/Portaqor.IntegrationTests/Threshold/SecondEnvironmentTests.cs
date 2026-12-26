using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

public sealed class SecondEnvironmentTests
{
    /// <summary>
    /// An access path that no rule uses is checked against the primary environment. One that only the second environment uses must not be,
    /// wherever its rule stands, or a valid configuration never becomes ready.
    /// </summary>
    [Theory]
    [InlineData("operation")]
    [InlineData("job watch")]
    [InlineData("job cancel")]
    [InlineData("job input")]
    [InlineData("note rule")]
    [InlineData("lookup rule")]
    public async Task A_path_that_only_the_second_environment_uses_is_not_checked_in_the_primary(string where)
    {
        var path = Rule.Path("depot");
        await using var world = await AccessWorld.StartAsync(
            p =>
            {
                if (where == "operation")
                    p.Operation<CaseInput, None>("depot.read").OnRecord("smp_depot", input => input.CaseId, Privilege.Read).Allow(path).OnSites("partners").Handle((_, _, _) => throw new NotSupportedException());
                else if (where == "note rule")
                    p.Files("depot.files", "smp_depot").Allow(Rule.SignedIn()).Notes(path).Can(FileActions.List).OnSites("partners");
                else if (where == "lookup rule")
                    p.Operation<CaseInput, None>("visit.move").OnRecord("smp_visit", input => input.CaseId, Privilege.Write).Allow(Rule.SignedIn())
                        .Lookup("smp_depotid", "smp_depot", input => input.CaseId, path).OnSites("partners").Handle((_, _, _) => throw new NotSupportedException());
                else
                {
                    var job = p.Job<CaseInput, None>("depot.report").OnRecord("smp_depot", input => input.CaseId, Privilege.Read).Allow(Rule.SignedIn()).OnSites("partners").StartableByPages();
                    if (where == "job watch") job.Watch(path);
                    else if (where == "job cancel") job.Cancel(path);
                    else job.Input<CaseInput>("more", path);
                    job.Handle((_, _, _) => throw new NotSupportedException());
                }
            },
            portals: [new PortalPlan("customers"), new PortalPlan("partners", Environment: "second")],
            settings: PathTests.Settings("depot", "read", "smp_depot via smp_contactid"),
            prepare: d =>
            {
                if (d.Name != "second") return;
                d.Table("smp_Depot", t => t.Lookup("smp_ContactId", "contact", "smp_contact_smp_depot"), name: "smp_Name");
                d.Table("smp_Visit", t => t.Lookup("smp_DepotId", "smp_depot", "smp_depot_smp_visit"), name: "smp_Name");
            });
        var second = await world.CheckAsync("second");
        var main = await world.CheckAsync("main");

        Assert.Equal(("", ""), (string.Join(" | ", main.Errors), string.Join(" | ", second.Errors)));
    }
}
