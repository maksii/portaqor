using Portaqor.Hosting;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

public sealed class ChildPermissionCheckTests
{
    [Theory]
    [InlineData(DataModel.Standard, false)]
    [InlineData(DataModel.Standard, true)]
    [InlineData(DataModel.Enhanced, false)]
    [InlineData(DataModel.Enhanced, true)]
    public async Task Each_explicit_role_list_is_compared_to_the_root_and_a_refresh_removes_the_warning(DataModel model, bool strict)
    {
        await using var world = await AccessWorld.StartAsync(
            portals: [new PortalPlan("customers", model)],
            settings: strict ? new() { ["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true" } : null);
        var site = world.Site;
        var first = site.Role("First");
        var second = site.Role("Second");
        var root = site.Permission("cases", "smp_case", Scope.Contact, Rights.None, [first, second], "smp_contact_smp_case");
        var middle = site.Permission("tasks", "smp_task", Scope.Parent, Rights.None, [first], "smp_case_smp_task", root);
        site.Permission("steps", "smp_step", Scope.Parent, Rights.Read, [first], "smp_task_smp_step", middle);
        // Different permission IDs and rights can produce the same guidance for the same pair of tables.
        site.Permission("steps write", "smp_step", Scope.Parent, Rights.Write, [second], "smp_task_smp_step", middle);
        // A child matching the root differs from its immediate parent. An empty list simply inherits.
        site.Permission("same", "smp_step", Scope.Parent, Rights.Read, [second, first], "smp_task_smp_step", middle);
        site.Permission("none", "smp_step", Scope.Parent, Rights.Read, [], "smp_task_smp_step", middle);

        var report = await world.CheckAsync();
        Assert.Empty(report.Errors);
        Assert.Equal(2, report.Known.Count);
        foreach (var table in (string[])["smp_task", "smp_step"])
        {
            var warning = Assert.Single(report.Known, text => text.Contains(table, StringComparison.Ordinal));
            Assert.Contains("smp_case", warning, StringComparison.Ordinal);
            Assert.Contains(strict ? "RequireChildPermissionRoles" : "inherits", warning, StringComparison.Ordinal);
        }

        // Without any registrations the same notices appear under unused permissions.
        var notices = world.Get<Notices>();
        Assert.Equal(2, notices.Unused.Count);
        site.SetActive(middle, false);
        world.Get<AccessFacts>().ClearAll();
        Assert.Empty((await world.CheckAsync()).Known);
        Assert.DoesNotContain(notices.Unused, item => item.Text.Contains("different web roles", StringComparison.Ordinal));
        Assert.Contains(notices.Unused, item => item.Text.Contains("inactive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Distinct_roots_on_the_same_child_table_keep_their_own_guidance()
    {
        await using var world = await AccessWorld.StartAsync();
        var site = world.Site;
        var first = site.Role("First");
        var second = site.Role("Second");
        var cases = site.Permission("cases", "smp_case", Scope.Contact, Rights.Read, [first], "smp_contact_smp_case");
        var contacts = site.Permission("contacts", "contact", Scope.Self, Rights.Read, [first]);
        site.Permission("of cases", "smp_task", Scope.Parent, Rights.Read, [second], "smp_case_smp_task", cases);
        site.Permission("of contacts", "smp_task", Scope.Parent, Rights.Read, [second], "smp_contact_smp_task", contacts);

        var report = await world.CheckAsync();
        Assert.Equal(2, report.Known.Count);
        foreach (var table in (string[])["smp_case", "contact"])
            Assert.Single(report.Known, warning => warning.Contains($"'{table}'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_chains_still_grant_nothing_and_a_child_alone_does_not_supply_a_role()
    {
        await using var world = await AccessWorld.StartAsync();
        var site = world.Site;
        var role = site.Role("Only on the child");
        var empty = site.Permission("empty", "smp_case", Scope.Contact, Rights.Read, [], "smp_contact_smp_case");
        var cycle = Guid.CreateVersion7();
        site.Permission("orphan", "smp_case", Scope.Parent, Rights.Read, [role], "smp_case_parent", Guid.CreateVersion7());
        site.Permission("circle", "smp_case", Scope.Parent, Rights.Read, [role], "smp_case_parent", cycle, id: cycle);
        site.Permission("child", "smp_case", Scope.Parent, Rights.Read, [role], "smp_case_parent", empty);
        var report = await world.CheckAsync();
        Assert.Empty(report.Errors);
        Assert.Empty(report.Known);
        var notices = world.Get<Notices>().Unused;
        foreach (var detail in (string[])["no web role", "circle", "does not exist"]) Assert.Contains(notices, notice => notice.Text.Contains(detail, StringComparison.Ordinal));
    }
}
