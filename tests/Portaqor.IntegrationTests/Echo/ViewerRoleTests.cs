using System.Net.Http.Json;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>Roles come from the site and contacts. A page can set only its own details.</summary>
public sealed class ViewerRoleTests(PostgresFixture postgres)
{
    public sealed record Editing(string Section, bool IsEditing, string Role);

    private static readonly string[] ViewerScopes = ["team", "private"];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verified_roles_are_filtered_per_scope_and_never_come_from_details()
    {
        var ada = Guid.NewGuid();
        var ben = Guid.NewGuid();
        Guid manager = default;
        await using var product = await Product.StartAsync(postgres, p =>
        {
            p.ContactCards(new ContactCardOptions { IncludeInactive = true }, "fullname");
            foreach (var name in ViewerScopes)
            {
                var scope = p.Scope(name).WithoutRecord("An editing room.").Allow(Rule.SignedIn())
                    .TrackPresence(includeContactIds: true).Details<Editing>();
                if (name == "team") scope.ViewerRoles(TimeSpan.Zero, "Manager", "Member", "Editor", "Inactive", "Anonymous");
            }
        }, new ProductOptions
        {
            Prepare = site =>
            {
                foreach (var id in new[] { ada, ben }) site.Dataverse.Add("contact", id, new { fullname = "Example" });
                manager = site.Website.Role("Manager");
                site.Website.Role("Member", authenticated: true);
                site.Website.Assign(ada, manager, site.Website.Role("Private"), site.Website.Role("Inactive", active: false),
                    site.Website.Role("Anonymous", anonymous: true));
                site.Website.Assign(ben, site.Website.Role("Editor"));
            },
        });
        await EchoWorld.IsReadingAsync(product);
        await Product.WaitForChangeListenerAsync(product);
        var subscriptions = new { scopes = new[] { new { name = "team", key = "a" }, new { name = "private", key = "a" } } };
        await using var first = await PageStream.OpenAsync(product.Client(ada), "customers", subscriptions);
        await using var second = await PageStream.OpenAsync(product.Client(ben), "customers", subscriptions);
        await first.UntilAsync("ready");
        await second.UntilAsync("ready");
        var page = Guid.Parse(second.Events.First(received => received.Event == "ready").Text("page"));
        using var client = product.Client(ben);
        var forged = new Editing("address", true, "Manager");
        using var response = await client.PostAsJsonAsync("/v1/customers/presence",
            new { page, scopes = new[] { new { name = "team", key = "a", details = forged, age = 0 } } }, Token);
        Assert.Equal(204, (int)response.StatusCode);

        var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        async Task<Dictionary<Guid, PresentContact<Editing>>> ReadAsync(string scope) =>
            (await system.Live.Presence.ViewersAsync<Editing>(scope, "a", new(), Token)).Items.ToDictionary(viewer => viewer.ContactId);
        await Eventually.PassesAsync(async () => Assert.Equal(2, (await ReadAsync("private")).Count));
        var before = product.Dataverse.Requests.For("contact").Count;
        Assert.All((await ReadAsync("private")).Values, viewer => Assert.Empty(viewer.Roles));
        Assert.Equal(before, product.Dataverse.Requests.For("contact").Count);
        var team = await ReadAsync("team");
        Assert.Equal(forged, team[ben].Details);
        Assert.Equal(["Editor", "Member"], team[ben].Roles);
        Assert.Equal(["Manager", "Member"], team[ada].Roles);
        Assert.Equal(before + 1, product.Dataverse.Requests.For("contact").Count);
        Assert.DoesNotContain("Manager", JsonSerializer.Serialize(team[ada]), StringComparison.Ordinal);
        Assert.DoesNotContain("Manager", first.Raw, StringComparison.Ordinal);

        product.Site.Website.Unassign(ada, manager);
        product.Dataverse.Update("contact", ben, new { statecode = 1 });
        team = await ReadAsync("team");
        Assert.Equal(["Member"], team[ada].Roles);
        Assert.Empty(team[ben].Roles);
        // Opting in to inactive cards does not grant inactive viewers any role.
        Assert.Equal("Example", (await system.Contacts.DescribeAsync([ben], Token))[ben].Get<string>("fullname"));
    }
}
