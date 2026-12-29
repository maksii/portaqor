using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests;

/// <summary><c>check --public-url</c>: mistakes in the settings of a portal, which otherwise only a browser shows.</summary>
public sealed class PortalCheckTests(PostgresFixture postgres)
{
    private const string Grant = "Connector/ImplicitGrantFlowEnabled";
    private const string Clients = "ImplicitGrantFlow/RegisteredClientId";
    private const string Policy = "HTTP/Content-Security-Policy";
    private const string Url = "https://api.example.com";

    [Fact]
    public async Task A_different_child_role_list_is_an_advisory_even_without_a_public_url()
    {
        await using var world = await StartAsync(DataModel.Standard);
        var site = world.Site.Website;
        var member = site.Role("private role");
        var root = site.Permission("private root", "account", Scope.Contact, Rights.Read, [member, site.Role("private senior")], "account_primary_contact");
        var child = site.Permission("private child", "contact", Scope.Parent, Rights.Read, [member], "contact_customer_accounts", root);

        var (code, output) = await world.Product.RunAsync("check");

        Assert.Equal(0, code);
        var warning = Assert.Single(output.Split(Environment.NewLine), line => line.StartsWith("warning: ", StringComparison.Ordinal) && line.Contains("child permission", StringComparison.Ordinal));
        foreach (var text in (string[])["customers", "'contact'", "'account'", "web roles", "root permission"]) Assert.Contains(text, warning, StringComparison.Ordinal);
        foreach (var text in (string[])["private", member.ToString(), root.ToString(), child.ToString()]) Assert.DoesNotContain(text, warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slow_portal_does_not_block_the_checks_of_the_other_sites()
    {
        await using var world = await Threshold.AccessWorld.StartAsync(portals: [new("customers"), new("partners"), new("sales")]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        world.Dataverse.Faults.Add(Fault.Until(release.Task), request =>
        {
            if (request.Table != "adx_sitesetting") return false;
            return Interlocked.Increment(ref asked) == 1;
        });
        var reading = world.Get<PortalCheck>().RunAsync(new Uri(Url), TestContext.Current.CancellationToken);
        try
        {
            await Eventually.TrueAsync(() => Volatile.Read(ref asked) >= 2, TimeSpan.FromSeconds(5), "another portal before the first answers");
        }
        finally
        {
            release.TrySetResult();
            var (faults, open) = await reading;
            Assert.Empty(open);
            Assert.Equal(["customers", "partners", "sales"], faults.Select(fault => fault.Split(':')[0]));
        }
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task Each_mistake_is_named_and_a_correct_site_has_none(DataModel model)
    {
        var settings = new List<Guid>();
        await using var world = await StartAsync(model);
        var (product, site, client) = (world.Product, world.Site, world.Site.Portal.ClientId);

        // As a new site: no policy, and the grant is on without a setting.
        await ShowsAsync([], (Clients, $"other; {client}"));
        await ShowsAsync([], (Grant.ToUpperInvariant(), "true"), (Clients, client), (Policy, $"script-src 'self'; connect-src 'self' {Url};"));

        await ShowsAsync([$"error: customers: The site setting {Grant} is False"], (Clients, client), (Grant, "False"));
        await ShowsAsync([$"error: customers: The site setting {Clients} does not have the client ID '{client}'"]);
        await ShowsAsync([$"error: customers: The site setting {Clients} does not have the client ID '{client}'"], (Clients, "other;" + client + "2"));
        await ShowsAsync([$"error: customers: The site setting {Clients} has the client ID '{client.ToUpperInvariant()}', but the service expects '{client}'."], (Clients, client.ToUpperInvariant()));
        await ShowsAsync([$"error: customers: The content security policy in the site setting {Policy} blocks calls to {Url}/, because connect-src does not allow it."], (Clients, client), (Policy, "connect-src 'self'"));
        await ShowsAsync([$"error: customers: The content security policy in the site setting {Policy} blocks calls to {Url}/, because it has no connect-src"], (Clients, client), (Policy, "default-src 'self'"));
        await ShowsAsync([
            $"error: customers: The site setting {Grant} is False",
            $"error: customers: The site setting {Clients} does not have the client ID",
            $"error: customers: The content security policy in the site setting {Policy} blocks calls",
        ], (Grant, "false"), (Policy, "connect-src 'self'"));

        // Without the option nobody asks, because older application users may not read these settings.
        Assert.Equal(0, (await product.RunAsync("check")).Code);

        async Task ShowsAsync(string[] findings, params (string Name, string Value)[] values)
        {
            foreach (var id in settings) product.Dataverse.Delete(Table(model), id);
            settings.Clear();
            settings.AddRange(values.Select(value => site.Website.Setting(value.Name, value.Value)));
            var (code, output) = await product.RunAsync("check", "--public-url", Url);
            var lines = Findings(output);
            Assert.Equal(findings.Length, lines.Count);
            foreach (var (expected, line) in findings.Zip(lines)) Assert.StartsWith(expected, line, StringComparison.Ordinal);
            Assert.Equal(findings.Length == 0 ? 0 : 1, code);
        }
    }

    [Theory]
    [InlineData(DataModel.Standard)]
    [InlineData(DataModel.Enhanced)]
    public async Task What_cannot_be_read_is_not_checked_and_no_mistake(DataModel model)
    {
        await using var world = await StartAsync(model);
        var (product, site) = (world.Product, world.Site.Website);
        site.Setting(Grant, "perhaps");
        site.Setting(Clients, site.Name, fromVariable: true);
        site.Setting(Policy, "connect-src 'self'", active: false);

        var (code, output) = await product.RunAsync("check", "--public-url", Url);

        Assert.Equal(0, code);
        Assert.Equal(
        [
            $"warning: customers: The site setting {Grant} was not checked, because its value is neither True nor False.",
            $"warning: customers: The site setting {Clients} was not checked, because its value comes from an environment variable.",
            $"warning: customers: The site setting {Policy} was not checked, because it is inactive. Activate or delete it.",
        ], Findings(output));

        site.Setting(Policy, "connect-src 'self'");
        Assert.Contains($"{Policy} was not checked, because it exists several times.", (await product.RunAsync("check", "--public-url", Url)).Output, StringComparison.Ordinal);

        // The application user may not read them.
        product.Dataverse.Faults.On(Table(model), Fault.Error(403, "0x80040220", "Principal user is missing prvRead privilege"));
        // In the enhanced data model the web roles are in the same table, which is an error of its own.
        (_, output) = await product.RunAsync("check", "--public-url", Url);
        Assert.StartsWith("warning: customers: The settings of the portal were not checked.", Assert.Single(Findings(output)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("api.example.com")]
    [InlineData("http://api.example.com")]
    [InlineData("https://api.example.com?x=1")]
    [InlineData("https://user@api.example.com")]
    public async Task Only_an_address_that_pages_can_call_is_taken(string url)
    {
        await using var product = await Product.BuildAsync(postgres, _ => { });

        var (code, output) = await product.RunAsync("check", "--public-url", url);

        Assert.Equal(CommandLine.UsageError, code);
        Assert.Contains("--public-url needs the address that pages call, such as https://api.example.com.", output, StringComparison.Ordinal);
    }

    private static string Table(DataModel model) => model is DataModel.Standard ? "adx_sitesetting" : "powerpagecomponent";

    /// <summary>Those about the portal. Other checks have opinions about the test server.</summary>
    private static List<string> Findings(string output) =>
        [.. output.Split(Environment.NewLine).Where(line => line.StartsWith("error: customers: ", StringComparison.Ordinal) || line.StartsWith("warning: customers: ", StringComparison.Ordinal))];

    private async Task<World> StartAsync(DataModel model)
    {
        var dataverse = await new FakeDataverse("main").StartAsync();
        var portal = await new FakePortal().StartAsync();
        var site = new ProductSite("customers", dataverse, dataverse.Site("customers", model), portal, model.ToString());
        return new World(await Product.BuildAsync(postgres, _ => { }, new ProductOptions { Sites = [site] }), site);
    }

    private sealed record World(Product Product, ProductSite Site) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Product.DisposeAsync();
            await Site.Portal.DisposeAsync();
            await Site.Dataverse.DisposeAsync();
        }
    }
}
