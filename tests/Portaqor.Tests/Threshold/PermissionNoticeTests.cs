using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

public sealed class PermissionNoticeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_security_roles_affect_the_tables_of_valid_chains_from_the_root_only(bool strict)
    {
        var site = Assert.Single(TestModel.Create(changes: [("Portaqor:Site:PermissionModel", "Enhanced"),
            ("Portaqor:Site:RequireChildPermissionRoles", strict ? "true" : "false")]).Require().Sites.Sites);
        var member = new WebRole(Guid.NewGuid(), "Member", true, false, false);
        var extra = new WebRole(Guid.NewGuid(), "Extra", true, false, false);
        var root = new TablePermission
        {
            Id = Guid.NewGuid(), Name = "cases", Table = "smp_case", IsActive = true, Scope = PermissionScope.Contact, Roles = [member.Id],
        };
        var task = root with { Id = Guid.NewGuid(), Name = "tasks", Table = "smp_task", Scope = PermissionScope.Parent, Parent = root.Id, Roles = [extra.Id] };
        var step = task with { Id = Guid.NewGuid(), Name = "steps", Table = "smp_step", Parent = task.Id, Roles = [] };
        var inactive = step with { Id = Guid.NewGuid(), Table = "smp_inactive", IsActive = false };
        var orphan = step with { Id = Guid.NewGuid(), Table = "smp_orphan", Parent = Guid.NewGuid(), Roles = [extra.Id] };
        var model = new SiteModel(site, SiteStorage.Enhanced, null, [member, extra],
            [root, task, step, step with { Id = Guid.NewGuid() }, inactive, orphan], true);

        var missing = Assert.Single(SiteModelReader.Problems(model), problem => problem.Text.Contains("names no security role", StringComparison.Ordinal));
        Assert.Contains("'Member'", missing.Text, StringComparison.Ordinal);
        Assert.Equal(["smp_case", "smp_step", "smp_task"], missing.Tables!.Order(StringComparer.Ordinal));
    }
}
