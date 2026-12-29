using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class PowerPagesEvaluationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sibling_permissions_reuse_their_paths_across_roles_and_denied_checks(bool generate)
    {
        await using var d = new FakeDataverse();
        d.Table("smp_Membership", t => t.Lookup("smp_Contact", "contact", "smp_contact_membership"), name: "smp_Name");
        d.Table("smp_Order", t => t.Lookup("smp_Membership", "smp_membership", "smp_membership_order"), name: "smp_Name");
        var site = d.Site("customers", DataModel.Enhanced, enhancedAuthorization: 3);
        var roles = Enumerable.Range(0, 24).Select(i => site.Role($"Role{i}")).ToArray();
        var contact = d.Add("contact", new { lastname = "Person" });
        var membership = d.Add("smp_membership", new { smp_name = "Mine", smp_contact = contact });
        var order = d.Add("smp_order", new { smp_name = "First", smp_membership = membership });
        var root = Guid.CreateVersion7();
        for (var i = 0; i < 96; i++)
            site.Permission($"Leaf{i}", "smp_order", Scope.Parent, Rights.Read | Rights.Write, [roles[0]], "smp_membership_order", root);
        site.Permission("Root", "smp_membership", Scope.Contact, Rights.Read, roles, "smp_contact_membership", id: root);

        if (generate)
        {
            d.Generate();
            d.Update("smp_order", order, new { smp_name = "Second" });
            var before = GC.GetAllocatedBytesForCurrentThread();
            d.Generate();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(bytes < 7 * 1024 * 1024, $"Regenerating filters allocated {bytes} bytes.");
            foreach (var role in roles)
                foreach (var right in new[] { Rights.Read, Rights.Write })
                    Assert.NotNull(d.Find("recordfilter", site.RecordFilterOf(role, right, "smp_order")));
        }
        else
        {
            Assert.Empty(site.Allowed(contact, Rights.Read, "smp_order"));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var denied = site.Allowed(contact, Rights.Read, "smp_order");
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Empty(denied);
            Assert.True(bytes < 4096, $"Checking a denied contact allocated {bytes} bytes.");
        }
        site.Assign(contact, roles[^1]);
        Assert.Equal([order], site.Allowed(contact, Rights.Write, "smp_order"));
        site.SetActive(root, false);
        Assert.Empty(site.Allowed(contact, Rights.Write, "smp_order"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_request_checks_each_activity_table_with_its_own_filter(bool taskFirst)
    {
        await using var d = new FakeDataverse();
        d.Table("Task", table => table.Activity(), name: "Subject", id: "ActivityId");
        d.Table("Email", table => table.Activity(), name: "Subject", id: "ActivityId");
        var site = d.Site("visits", DataModel.Enhanced, enhancedAuthorization: 3);
        var role = site.Role("Reader");
        var contact = d.Add("contact", new { lastname = "Person" });
        site.Assign(contact, role);
        var user = site.MapUser(contact);
        site.Permission("Tasks", "task", Scope.Global, Rights.Read, [role]);
        var task = d.Find("task", d.Add("task", new { subject = "Visible" }))!;
        var email = d.Find("email", d.Add("email", new { subject = "Hidden" }))!;
        d.Generate();
        lock (d.Store.Gate)
        {
            var principal = new Principal(d, user, null);
            Assert.Equal(taskFirst, principal.May(Rights.Read, taskFirst ? task : email));
            Assert.True(principal.May(Rights.Read, task));
            Assert.False(principal.May(Rights.Read, email));
            Assert.False(principal.May(Rights.Write, task));
        }
    }

    [Fact]
    public async Task A_custom_filter_is_parsed_once_per_scan_and_rechecked_after_changes()
    {
        await using var d = new FakeDataverse();
        var site = d.Site("customers", DataModel.Enhanced, enhancedAuthorization: 3);
        var role = site.Role("Reader");
        var contact = d.Add("contact", new { lastname = "Person" });
        site.Assign(contact, role);
        site.Permission("North", "account", Scope.Custom, Rights.Read, [role],
            fetchXml: "<fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='North'/></filter></entity></fetch>");
        for (var i = 0; i < 256; i++) d.Add("account", new { name = i % 2 == 0 ? "North" : "South" });

        var expected = d.Rows("account").Where(row => site.Allows(contact, Rights.Read, "account", row.Id)).Select(row => row.Id).ToHashSet();
        Assert.Equal(128, expected.Count);
        Assert.True(site.Allowed(contact, Rights.Read, "account").SetEquals(expected));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = site.Allowed(contact, Rights.Read, "account");
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(actual.SetEquals(expected));
        Assert.True(bytes < 1024 * 1024, $"Scanning 256 rows allocated {bytes} bytes.");

        d.Update("account", expected.First(), new { name = "South" });
        Assert.Equal(127, site.Allowed(contact, Rights.Read, "account").Count);
        site.Unassign(contact, role);
        Assert.Empty(site.Allowed(contact, Rights.Read, "account"));
    }

    [Fact]
    public async Task Custom_filters_are_only_parsed_if_the_grant_is_needed()
    {
        await using var d = new FakeDataverse();
        var site = d.Site("customers", DataModel.Enhanced, enhancedAuthorization: 3);
        var contact = d.Add("contact", new { lastname = "Person" });
        var account = d.Add("account", new { name = "North" });
        var global = site.Permission("First", "account", Scope.Global, Rights.Read, [site.AuthenticatedUsers]);
        site.Permission("Second", "account", Scope.Custom, Rights.Read, [site.AuthenticatedUsers], fetchXml: "malformed");

        Assert.Equal([account], site.Allowed(contact, Rights.Read, "account"));
        site.SetActive(global, false);
        Assert.Throws<DataverseError>(() => site.Allowed(contact, Rights.Read, "account"));
        site.SetEnhancedAuthorization(0);
        Assert.Empty(site.Allowed(contact, Rights.Read, "account"));
    }

    [Fact]
    public async Task Repeated_membership_checks_use_the_smaller_side_of_a_many_to_many_relationship()
    {
        await using var d = new FakeDataverse();
        var link = d.ManyToMany("smp_members", "account", "contact");
        var group = d.Add("account", new { name = "North" });
        var other = d.Add("account", new { name = "South" });
        var members = Enumerable.Range(0, 256).Select(_ => d.Add("contact", new { lastname = "Person" })).ToArray();
        foreach (var member in members) d.Link(link.SchemaName, group, member);
        d.Link(link.SchemaName, other, members[^1]);
        lock (d.Store.Gate)
        {
            d.Engine.Associate(link, group, members[^1], d.SystemUserId);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 256; i++)
                d.Engine.Associate(link, group, members[^1], d.SystemUserId);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(bytes < 8192, $"Checking 256 memberships allocated {bytes} bytes.");
        }
        Assert.Equal(257, d.Rows(link.Intersect).Count);
        d.Unlink(link.SchemaName, group, members[^1]);
        d.Unlink(link.SchemaName, group, members[^1]);
        var remaining = Assert.Single(d.Rows(link.Intersect), row => row.LookupId(link.SecondColumn) == members[^1]);
        Assert.Equal(other, remaining.LookupId(link.FirstColumn));
        d.Link(link.SchemaName, group, members[^1]);
        Assert.Equal(257, d.Rows(link.Intersect).Count);
    }

    [Fact]
    public async Task Repeated_checks_for_one_table_do_not_allocate_a_privilege_name_per_row()
    {
        await using var d = new FakeDataverse();
        var row = d.Find("account", d.Add("account", new { name = "North" }))!;
        lock (d.Store.Gate)
        {
            var principal = new Principal(d, d.SystemUserId, null);
            Assert.True(principal.May(Rights.Read, row));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var allowed = 0;
            for (var i = 0; i < 1024; i++)
                if (principal.May(Rights.Read, row)) allowed++;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(1024, allowed);
            Assert.True(bytes < 8192, $"Checking 1024 rows allocated {bytes} bytes.");
        }
    }
}
