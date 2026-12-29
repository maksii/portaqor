using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

public sealed class ChildPermissionTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(30);
    private readonly Guid _member = Guid.CreateVersion7();
    private readonly Guid _senior = Guid.CreateVersion7();
    private readonly Guid _childOnly = Guid.CreateVersion7();
    private readonly Guid _neither = Guid.CreateVersion7();
    private readonly Dictionary<Guid, Guid> _orders = [];
    private Guid _memberRole;
    private Guid _seniorRole;
    private Guid _childRole;
    private Guid _childPermission;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Order_subscriptions_follow_the_configured_role_policy_on_open_and_recheck(bool strict)
    {
        await using var product = await StartAsync(strict, Prepare);
        await EchoWorld.IsReadingAsync(product);
        await using var other = await product.StartAnotherAsync();
        await Product.WaitForChangeListenerAsync(product, other);
        var system = EchoWorld.Call(other, new Originator(OriginatorKind.System, Name: "erp"), "customers");

        await using var member = await OpenAsync(product, _member);
        await using var senior = await OpenAsync(product, _senior);
        await using var childOnly = await OpenAsync(product, _childOnly);
        await using var neither = await OpenAsync(product, _neither);
        await AssertReadyAsync(member, true);
        await AssertReadyAsync(senior, !strict);
        await AssertReadyAsync(childOnly, false);
        await AssertReadyAsync(neither, false);

        // A cache clear on another instance must reach both the retained grant and the contact's roles.
        var (contact, stream, role) = strict ? (_member, member, _memberRole) : (_senior, senior, _seniorRole);
        await CheckDeliveryAsync(stream);
        // Strict sites lose only the child match. At a default site a child-only role cannot replace the parent.
        product.Site.Website.Unassign(contact, role).Assign(contact, strict ? _seniorRole : _childRole);
        await system.Access.ClearContactAsync(contact, Token);
        await AssertRevokedAsync(stream);
        await using var reopened = await OpenAsync(product, contact);
        await AssertReadyAsync(reopened, false);

        // A disabled child still denies access after both permissions match the contact.
        product.Site.Website.Assign(contact, _memberRole);
        await EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers").Access.ClearContactAsync(contact, Token);
        await using var restored = await OpenAsync(product, contact);
        await AssertReadyAsync(restored, true);
        await CheckDeliveryAsync(restored);
        Assert.DoesNotContain(reopened.Events, frame => frame.Event == "changed");
        product.Site.Website.SetActive(_childPermission, false);
        await system.Access.ClearSiteAsync("customers", Token);
        await AssertRevokedAsync(restored);
        await using var disabled = await OpenAsync(product, contact);
        await AssertReadyAsync(disabled, false);

        async Task CheckDeliveryAsync(PageStream page)
        {
            await system.Live.ChangedAsync("order", _orders[contact], Token);
            await page.UntilAsync("changed");
            Assert.Equal(_orders[contact].ToString(), Assert.Single(page.Events, frame => frame.Event == "changed").Text("key"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ten_tabs_share_one_read_of_fifty_child_rows_and_one_check_on_revocation(bool strict)
    {
        var contact = strict ? _member : _senior;
        Guid[] orders = [];
        await using var product = await StartAsync(strict, site =>
        {
            Prepare(site);
            var membership = site.Dataverse.Add("smp_membership", new { smp_contactid = contact });
            orders = [.. Enumerable.Range(0, 50).Select(_ => site.Dataverse.Add("smp_order", new { smp_membershipid = membership }))];
        });
        await EchoWorld.IsReadingAsync(product);
        await using var other = await product.StartAnotherAsync();
        await Product.WaitForChangeListenerAsync(product, other);
        var system = EchoWorld.Call(other, new Originator(OriginatorKind.System, Name: "erp"), "customers");
        var role = strict ? _memberRole : _seniorRole;
        var requests = product.Dataverse.Requests;
        requests.Clear();

        using var client = product.Client(contact);
        var topics = new { scopes = orders.Select(key => new { name = "order", key }).ToArray() };
        var tabs = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PageStream.OpenAsync(client, "customers", topics)));
        try
        {
            await Task.WhenAll(tabs.Select(tab => tab.UntilAsync("ready")));
            Assert.All(tabs, tab => Assert.Equal("""{"refused":[]}""", tab.Events[0].Data));
            Assert.Single(requests.For("contact"));
            Assert.Single(requests.For("smp_order"));
            requests.Clear();

            product.Site.Website.Unassign(contact, role).Assign(contact, strict ? _seniorRole : _childRole);
            await system.Access.ClearContactAsync(contact, Token);
            await Task.WhenAll(tabs.Select(AssertRevokedAsync));
            Assert.Single(requests.For("contact"));
            Assert.Empty(requests.For("smp_order"));
        }
        finally
        {
            foreach (var tab in tabs) await tab.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignalR_checks_child_roles_and_the_order_owner_on_each_subscription(bool strict)
    {
        await using var product = await StartAsync(strict, Prepare, signalR: true);
        await EchoWorld.IsReadingAsync(product);
        var portal = product.Site.Portal;
        var own = _orders[_senior];
        var foreign = _orders[_member];
        await using var page = LivePage.Start(new LivePageSettings(product.Url, "customers", portal.Url, portal.ClientId, portal.SignIn(new PortalContact(_senior)))
        {
            SignalR = true,
            Scopes = [new { name = "order", key = own }, new { name = "order", key = foreign }],
        });
        var refused = $$"""["refused",[{"name":"order","key":"{{own}}"}]]""";
        await page.UntilAsync($$"""["refused",[{"name":"order","key":"{{foreign}}"}]]""");
        if (!strict)
        {
            await page.UntilAsync("[\"ready\"]");
            var system = EchoWorld.Call(product, new Originator(OriginatorKind.System, Name: "erp"), "customers");
            await system.Live.ChangedAsync("order", foreign, Token);
            await system.Live.ChangedAsync("order", own, Token);
            await page.UntilAsync($$"""["changed","{{own}}"]""");
            Assert.DoesNotContain($$"""["changed","{{foreign}}"]""", page.Lines);
            product.Site.Website.Unassign(_senior, _seniorRole).Assign(_senior, _childRole);
            await system.Access.ClearContactAsync(_senior, Token);
        }

        await page.UntilAsync(refused);
    }

    private Task<Product> StartAsync(bool strict, Action<ProductSite> prepare, bool signalR = false)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Portaqor:Decisions:MaxAge"] = "00:30:00",
            ["Portaqor:Live:MaxDecisionAge"] = "00:30:00",
            ["Portaqor:Live:RecheckEvery"] = "00:00:01",
        };
        if (strict) settings["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true";
        return Product.StartAsync(postgres, p =>
            p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline()).MaxDecisionAge(Long).MaxRecordAge(Long).RecheckEvery(TimeSpan.FromHours(1)),
            new ProductOptions
            {
                Prepare = prepare,
                Settings = settings,
                Services = services => { if (signalR) services.AddPortaqorSignalR(); },
            });
    }

    private void Prepare(ProductSite site)
    {
        site.Dataverse.Table("smp_Membership", table => table.Lookup("smp_ContactId", "contact", "smp_contact_membership"), name: "smp_Name");
        site.Dataverse.Table("smp_Order", table => table.Lookup("smp_MembershipId", "smp_membership", "smp_membership_order"), name: "smp_Name");
        foreach (var contact in new[] { _member, _senior, _childOnly, _neither })
        {
            site.Dataverse.Add("contact", contact, new { fullname = "Invented" });
            var membership = site.Dataverse.Add("smp_membership", new { smp_contactid = contact });
            _orders.Add(contact, site.Dataverse.Add("smp_order", new { smp_membershipid = membership }));
        }

        _memberRole = site.Website.Role("Member");
        _seniorRole = site.Website.Role("Senior Member");
        _childRole = site.Website.Role("Child only");
        var parent = site.Website.Permission("own memberships", "smp_membership", Scope.Contact, Rights.Read, [_memberRole, _seniorRole], "smp_contact_membership");
        _childPermission = site.Website.Permission("orders", "smp_order", Scope.Parent, Rights.Read | Rights.Write, [_memberRole, _childRole], "smp_membership_order", parent);
        site.Website.Assign(_member, _memberRole).Assign(_senior, _seniorRole).Assign(_childOnly, _childRole);
    }

    private Task<PageStream> OpenAsync(Product product, Guid contact)
    {
        var own = _orders[contact];
        var foreign = _orders[contact == _member ? _senior : _member];
        return PageStream.OpenAsync(product.Client(contact), "customers", new { scopes = new[] { new { name = "order", key = own }, new { name = "order", key = foreign } } });
    }

    private static async Task AssertReadyAsync(PageStream stream, bool allowed)
    {
        await stream.UntilAsync("ready");
        Assert.Equal(allowed ? """{"refused":[1]}""" : """{"refused":[0,1]}""", stream.Events[0].Data);
    }

    private static async Task AssertRevokedAsync(PageStream stream)
    {
        await stream.UntilAsync("end");
        Assert.Equal("""end {"reason":"permission"}""", stream.Events[^1].ToString());
    }
}
