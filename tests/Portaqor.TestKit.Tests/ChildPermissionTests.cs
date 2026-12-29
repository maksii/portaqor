using System.Net;
using Xunit;

namespace Portaqor.TestKit.Tests;

/// <summary>Exercise the published test host as a consumer would, through its page client.</summary>
public sealed class ChildPermissionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(DataModel.Standard, false, false)]
    [InlineData(DataModel.Enhanced, false, false)]
    [InlineData(DataModel.Enhanced, true, false)]
    [InlineData(DataModel.Standard, false, true)]
    [InlineData(DataModel.Enhanced, true, true)]
    public async Task Orders_inherit_the_roles_of_the_membership_unless_the_host_requires_child_roles(
        DataModel storage, bool enhanced, bool strict)
    {
        Guid root = Guid.Empty, orders = Guid.Empty, lines = Guid.Empty, memberRole = Guid.Empty, lineRole = Guid.Empty;
        var settings = new Dictionary<string, string?>();
        if (strict) settings["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true";
        await using var host = await PortaqorTestHost.StartAsync(Register, new PortaqorTestOptions
        {
            DataModel = storage,
            EnhancedAuthorization = enhanced,
            Settings = settings,
            Prepare = (d, site) =>
            {
                d.Table("smp_Membership", t => t.Lookup("smp_ContactId", "contact", "smp_contact_membership"), name: "smp_Name");
                d.Table("smp_Order", t => t.Lookup("smp_MembershipId", "smp_membership", "smp_membership_order"), name: "smp_Name");
                d.Table("smp_Line", t => t.Lookup("smp_OrderId", "smp_order", "smp_order_line"), name: "smp_Name");
                memberRole = site.Role("Member");
                lineRole = site.Role("Line Reader");
                root = site.Permission("My memberships", "smp_membership", Scope.Contact, Rights.Read,
                    [memberRole, site.Role("Senior Member")], "smp_contact_membership");
                orders = site.Permission("Orders", "smp_order", Scope.Parent, Rights.Read | Rights.Write,
                    [memberRole], "smp_membership_order", root);
                lines = site.Permission("Lines", "smp_line", Scope.Parent, Rights.Read, [lineRole], "smp_order_line", orders);
            },
        }, Cancel);

        var d = host.Dataverse;
        var senior = d.Contact("Ada", "Senior Member");
        var member = d.Contact("Ben", "Member");
        var stranger = d.Contact("Cal");
        var childOnly = d.Contact("Dee", "Line Reader");
        Guid Order(Guid contact)
        {
            var membership = d.Add("smp_membership", new { smp_name = "My membership", smp_contactid = contact });
            return d.Add("smp_order", new { smp_name = "Initial", smp_membershipid = membership });
        }
        var own = Order(senior);
        var other = Order(member);
        var line = d.Add("smp_line", new { smp_name = "Item", smp_orderid = own });
        var childLine = d.Add("smp_line", new { smp_name = "Other", smp_orderid = Order(childOnly) });

        await CheckOrderAsync(host.PageClient(member), other, true);
        await CheckOrderAsync(host.PageClient(stranger), Order(stranger), false);
        var page = host.PageClient(senior);
        await CheckOrderAsync(page, other, false);
        await CheckOrderAsync(page, own, !strict);
        await DeniedAsync(host.PageClient(childOnly), "line", new CopyOrder(childLine));
        if (strict)
        {
            await DeniedAsync(page, "line", new CopyOrder(line));
            host.Site.Assign(senior, memberRole);
            await CheckOrderAsync(page, own, true);
            await DeniedAsync(page, "line", new CopyOrder(line));
            host.Site.Assign(senior, lineRole);
        }

        Assert.Equal("Item", (await page.CallAsync<Copied>("line", new CopyOrder(line), Cancel)).Name);
        foreach (var level in new[] { root, orders, lines })
        {
            host.Site.SetActive(level, false);
            await DeniedAsync(page, "line", new CopyOrder(line));
            host.Site.SetActive(level, true);
            Assert.Equal("Item", (await page.CallAsync<Copied>("line", new CopyOrder(line), Cancel)).Name);
        }
    }

    private static void Register(PortaqorBuilder p)
    {
        foreach (var (name, table) in new[] { ("order", "smp_order"), ("line", "smp_line") })
            p.Operation<CopyOrder, Copied>(name).OnRecord(table, input => input.OrderId, Privilege.Read)
                .Allow(Rule.Baseline()).Reads("smp_name").ReadOnly().Handle(async (context, _, token) =>
                    new Copied((await context.Record.ReadAsync<OrderRow>(token)).Name));
        p.Operation<RenameOrder, None>("rename").OnRecord("smp_order", input => input.OrderId, Privilege.Write)
            .Allow(Rule.Baseline()).Writes("smp_name").Handle(async (context, input, token) =>
            {
                await context.Record.UpdateAsync(new { smp_name = input.Name }, token);
                return None.Value;
            });
    }

    private static async Task CheckOrderAsync(PageClient page, Guid order, bool allowed)
    {
        var read = new CopyOrder(order);
        var write = new RenameOrder(order, "Updated");
        if (!allowed)
        {
            await DeniedAsync(page, "order", read);
            await DeniedAsync(page, "rename", write);
            return;
        }
        Assert.Equal("Initial", (await page.CallAsync<Copied>("order", read, Cancel)).Name);
        await page.CallAsync<None>("rename", write, Cancel);
        Assert.Equal("Updated", (await page.CallAsync<Copied>("order", read, Cancel)).Name);
    }

    private static async Task DeniedAsync(PageClient page, string operation, object input)
    {
        var error = await Assert.ThrowsAsync<PageException>(() => page.CallAsync<None>(operation, input, Cancel));
        Assert.Equal((HttpStatusCode.Forbidden, "denied"), (error.Status, error.Code));
    }
}
