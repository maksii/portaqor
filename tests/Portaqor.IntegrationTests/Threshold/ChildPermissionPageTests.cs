using System.Text.Json.Serialization;
using Portaqor.IntegrationTests.Echo;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>A portal added a second membership role after the child permission was exported.</summary>
public sealed class ChildPermissionPageTests(PostgresFixture postgres)
{
    private readonly Member _member = new("Member");
    private readonly Member _senior = new("Senior");
    private readonly Member _childOnly = new("Child only");
    private readonly Member _neither = new("Neither");
    private Guid _seniorRole;
    private Guid _parent;
    private Guid _child;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Member(string Name)
    {
        public Guid Contact { get; } = Guid.NewGuid();
        public Guid Order { get; } = Guid.NewGuid();
    }

    public sealed record OrderId(Guid Id);
    public sealed record Order([property: JsonPropertyName("smp_name")] string Name);

    private static void Register(PortaqorBuilder p)
    {
        p.Operation<OrderId, Order>("order.read").OnRecord("smp_order", input => input.Id, Privilege.Read)
            .Reads("smp_name").Allow(Rule.Baseline()).ReadOnly()
            .Handle((context, _, token) => context.Record.ReadAsync<Order>(token));
        p.Operation<None, Page<Order>>("order.list").OnList("smp_order").Reads("smp_name").Allow(Rule.Baseline()).ReadOnly()
            .Handle((context, _, token) => context.List.QueryAsync<Order>(FetchQuery.From("smp_order").Select("smp_name"), new PageRequest(), token));
        p.Operation<OrderId, None>("order.change").OnRecord("smp_order", input => input.Id, Privilege.Write)
            .Writes("smp_name").Allow(Rule.Baseline()).Handle(async (context, _, token) =>
            {
                await context.Record.UpdateAsync(new { smp_name = "Changed" }, token);
                return None.Value;
            });
        p.Operation<OrderId, OrderId>("order.editable").OnRecord("smp_order", input => input.Id, Privilege.Read | Privilege.Write)
            .SharesRecordCheck().MaxDecisionAge(TimeSpan.FromMinutes(1)).Allow(Rule.Baseline())
            .Handle((context, _, _) => Task.FromResult(new OrderId(context.Record.Id)));
    }

    private void Prepare(ProductSite site)
    {
        var data = site.Dataverse;
        data.Table("smp_Membership", t => t.Lookup("smp_ContactId", "contact", "smp_contact_membership"), name: "smp_Name");
        data.Table("smp_Order", t => t.Lookup("smp_MembershipId", "smp_membership", "smp_membership_order"), name: "smp_Name");
        foreach (var member in new[] { _member, _senior, _childOnly, _neither })
        {
            data.Add("contact", member.Contact, new { fullname = member.Name });
            var membership = data.Add("smp_membership", new { smp_name = member.Name, smp_contactid = member.Contact });
            data.Add("smp_order", member.Order, new { smp_name = member.Name, smp_membershipid = membership });
        }

        var portal = site.Website;
        var regular = portal.Role("Member");
        _seniorRole = portal.Role("Senior Member");
        var extra = portal.Role("Child only");
        _parent = portal.Permission("memberships", "smp_membership", Scope.Contact, Rights.Read, [regular, _seniorRole], "smp_contact_membership");
        _child = portal.Permission("orders", "smp_order", Scope.Parent, Rights.Read | Rights.Write, [regular, extra], "smp_membership_order", _parent);
        portal.Assign(_member.Contact, regular).Assign(_senior.Contact, _seniorRole).Assign(_childOnly.Contact, extra);
    }

    private Task<Product> StartAsync(bool strict = false) => Product.StartAsync(postgres, Register, new ProductOptions
    {
        Prepare = Prepare,
        Settings = strict ? new Dictionary<string, string?> { ["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true" } : [],
    });

    private static PageCall Call(Product host, Member caller, string action, Member? owner = null) =>
        new(host.Url, host.Site.Name, host.Site.Portal.Url, host.Site.Portal.Token(caller.Contact), $"operations/order.{action}",
            action == "list" ? new { } : new OrderId((owner ?? caller).Order));

    [Fact]
    public async Task Reading_an_order_follows_the_membership_even_when_the_child_omits_a_role()
    {
        await using var host = await StartAsync();
        foreach (var caller in new[] { _member, _senior })
        {
            var read = await Call(host, caller, "read").SendAsync(Token);
            Assert.True(read.Status == 200, read.Text);
            Assert.Equal(caller.Name, read.Json.GetProperty("smp_name").GetString());
        }

        Assert.Equal("403 denied", (await Call(host, _senior, "read", _member).SendAsync(Token)).Outcome);
    }

    [Fact]
    public async Task Each_member_lists_only_orders_of_their_membership()
    {
        await using var host = await StartAsync();
        foreach (var caller in new[] { _member, _senior })
        {
            var list = await Call(host, caller, "list").SendAsync(Token);
            Assert.Equal(caller.Name, Assert.Single(list.Json.GetProperty("items").EnumerateArray()).GetProperty("smp_name").GetString());
        }
    }

    [Fact]
    public async Task Both_parent_roles_may_change_their_own_order_only()
    {
        await using var host = await StartAsync();
        Assert.Equal("403 denied", (await Call(host, _senior, "change", _member).SendAsync(Token)).Outcome);
        Assert.Equal("403 denied", (await Call(host, _member, "change", _senior).SendAsync(Token)).Outcome);
        Assert.Empty(host.Dataverse.Requests.Writes);
        foreach (var caller in new[] { _member, _senior })
        {
            Assert.Equal(200, (await Call(host, caller, "change").SendAsync(Token)).Status);
            Assert.Equal("Changed", host.Dataverse.Find("smp_order", caller.Order)!["smp_name"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_role_never_grants_access_and_a_site_can_require_it_in_addition(bool strict)
    {
        await using var host = await StartAsync(strict);
        Assert.Equal(200, (await Call(host, _member, "read").SendAsync(Token)).Status);
        await RefusedAsync(host, _childOnly);
        await RefusedAsync(host, _neither);
        if (strict) await RefusedAsync(host, _senior);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("parent")]
    [InlineData("child")]
    public async Task Revocation_invalidates_a_shared_check_as_well_as_reads_lists_and_writes(string change)
    {
        await using var host = await StartAsync();
        await Product.WaitForChangeListenerAsync(host);
        var page = Call(host, _senior, "editable");
        var replay = page with { Key = PageCall.NewKey() };
        Assert.Equal(200, (await replay.SendAsync(Token)).Status);
        Assert.Equal(200, (await page.SendAsync(Token)).Status);
        Assert.Single(host.Dataverse.Requests.For("smp_order"));
        var access = EchoWorld.Call(host, new Originator(OriginatorKind.System, Name: "erp"), host.Site.Name).Access;
        if (change == "role")
        {
            host.Site.Website.Unassign(_senior.Contact, _seniorRole);
            await access.ClearContactAsync(_senior.Contact, Token);
        }
        else
        {
            host.Site.Website.SetActive(change == "child" ? _child : _parent, false);
            await access.ClearSiteAsync(host.Site.Name, Token);
        }

        Assert.Equal("403 denied", (await replay.SendAsync(Token)).Outcome);
        await RefusedAsync(host, _senior);
    }

    private static async Task RefusedAsync(Product host, Member caller)
    {
        foreach (var action in new[] { "editable", "read", "change" })
            Assert.Equal("403 denied", (await Call(host, caller, action).SendAsync(Token)).Outcome);
        var list = await Call(host, caller, "list").SendAsync(Token);
        Assert.Empty(list.Json.GetProperty("items").EnumerateArray());
        Assert.Empty(host.Dataverse.Requests.Writes);
    }
}
