using Portaqor.Calls;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A full page of viewers uses the same server-side role resolution as a caller.</summary>
public sealed class ViewerRoleReadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_full_page_has_one_contact_batch_per_site_and_respects_revocation(bool enhanced)
    {
        var main = enhanced ? new PortalPlan("customers", DataModel.Enhanced, "Enhanced") : new PortalPlan("customers");
        await using var world = await AccessWorld.StartAsync(portals: [main, new PortalPlan("other")]);
        var role = world.Site.Role("Editor");
        var repeated = world.Site.Role("Repeated");
        world.Site.Role("repeated");
        var contacts = Enumerable.Range(0, 100).Select(_ => world.Contact(null, null, role, repeated)).ToArray();
        var reader = world.Get<CallerReader>();
        var token = AccessWorld.Token;
        var originator = new Originator(OriginatorKind.System, Name: "erp");
        var call = world.Call(originator: originator);
        Task<IReadOnlyList<string>[]> PageAsync(string site) =>
            reader.ViewerRolesAsync(world.Call(originator: originator, site: site), contacts, ["Editor", "editor", "Repeated"], TimeSpan.FromMinutes(1), token);
        int Reads() => world.Dataverse.Requests.For("contact").Count;
        Assert.All(await PageAsync("customers"), roles => Assert.Equal("Editor", Assert.Single(roles)));
        Assert.Equal(1, Reads());
        Assert.All(await PageAsync("customers"), roles => Assert.Equal("Editor", Assert.Single(roles)));
        Assert.Equal(1, Reads());
        Assert.All(await PageAsync("other"), roles => Assert.Empty(roles));
        Assert.Equal(2, Reads());
        world.Site.Unassign(contacts[0], role);
        await world.Get<IAccessCacheFactory>().Create(call).ClearContactAsync(contacts[0], token);
        var changed = await PageAsync("customers");
        Assert.Empty(changed[0]);
        Assert.All(changed.Skip(1), roles => Assert.Equal("Editor", Assert.Single(roles)));
        Assert.Equal(3, Reads());
    }
}
