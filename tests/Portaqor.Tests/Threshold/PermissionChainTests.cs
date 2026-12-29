using Portaqor.Threshold;

namespace Portaqor.Tests.Threshold;

public sealed class PermissionChainTests
{
    private static readonly Guid Member = Guid.NewGuid(), Senior = Guid.NewGuid(), Editor = Guid.NewGuid();

    private static readonly TablePermission Root = new()
    {
        Id = Guid.NewGuid(), Name = "memberships", IsActive = true, Scope = PermissionScope.Contact, Roles = [Member, Senior],
    };

    private static readonly TablePermission Middle = new()
    {
        Id = Guid.NewGuid(), Name = "orders", IsActive = true, Scope = PermissionScope.Parent, Parent = Root.Id, Roles = [Member],
    };

    private static readonly TablePermission Leaf = new()
    {
        Id = Guid.NewGuid(), Name = "lines", IsActive = true, Scope = PermissionScope.Parent, Parent = Middle.Id, Roles = [Editor],
    };

    private static SiteModel Model(bool strict, params TablePermission[] permissions)
    {
        var settings = TestModel.Short();
        if (strict) settings["Portaqor:Site:RequireChildPermissionRoles"] = "true";
        var site = Assert.Single(TestModel.Create(settings: settings).Require().Sites.Sites);
        return new SiteModel(site, SiteStorage.Standard, null, [], permissions, false);
    }

    [Fact]
    public void A_role_on_the_root_reaches_every_level_but_a_child_role_alone_gives_nothing()
    {
        var site = Model(false, Root, Middle, Leaf);
        Assert.Equal([Leaf, Middle, Root], BaselineCompiler.Chain(site, Leaf, [Senior]).Chain);
        Assert.Equal([Leaf, Middle, Root], BaselineCompiler.Chain(site, Leaf, [Member]).Chain);
        Assert.Equal("The contact has no web role of 'memberships'.", BaselineCompiler.Chain(site, Leaf, [Editor]).Reason);
        Assert.Null(BaselineCompiler.Chain(site, Leaf, []).Chain);
    }

    [Fact]
    public void Strict_sites_can_require_different_roles_at_each_level_and_skip_empty_child_lists()
    {
        var site = Model(true, Root, Middle, Leaf);
        Assert.Equal("The contact has no web role of 'lines'.", BaselineCompiler.Chain(site, Leaf, [Member]).Reason);
        Assert.Equal("The contact has no web role of 'orders'.", BaselineCompiler.Chain(site, Leaf, [Editor, Senior]).Reason);
        Assert.Equal([Leaf, Middle, Root], BaselineCompiler.Chain(site, Leaf, [Editor, Member]).Chain);
        var empty = Middle with { Roles = [] };
        Assert.Equal([Leaf, empty, Root], BaselineCompiler.Chain(Model(true, Root, empty, Leaf), Leaf, [Editor, Senior]).Chain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_path_is_shared_only_within_one_site_snapshot_and_the_roles_are_always_checked(bool strict)
    {
        var site = Model(strict, Root, Middle, Leaf);
        var first = BaselineCompiler.Chain(site, Leaf, [Member, Editor]).Chain;
        Assert.NotNull(first);
        Assert.Same(first, BaselineCompiler.Chain(site, Leaf, [Member, Editor, Senior]).Chain);
        if (first is IList<TablePermission> levels)
            Assert.Throws<NotSupportedException>(() => levels[0] = Root);

        Assert.Null(BaselineCompiler.Chain(site, Leaf, [Editor]).Chain);
        Assert.Equal(strict, BaselineCompiler.Chain(site, Leaf, [Senior]).Chain is null);
        var opposite = Model(!strict, Root, Middle, Leaf);
        Assert.Equal(strict, BaselineCompiler.Chain(opposite, Leaf, [Senior]).Chain is not null);
        var changed = Model(strict, Root with { Roles = [Senior] }, Middle, Leaf);
        Assert.Null(BaselineCompiler.Chain(changed, Leaf, [Member, Editor]).Chain);
        Assert.Same(first, BaselineCompiler.Chain(site, Leaf, [Member, Editor]).Chain);
    }

    [Fact]
    public void A_cached_path_keeps_the_first_refusal_in_leaf_to_root_order()
    {
        var site = Model(true, Middle, Leaf);
        Assert.Equal("The contact has no web role of 'lines'.", BaselineCompiler.Chain(site, Leaf, [Member]).Reason);
        Assert.Equal("The parent of 'orders' does not exist on this site.", BaselineCompiler.Chain(site, Leaf, [Member, Editor]).Reason);
        Assert.Null(BaselineCompiler.Chain(site, Leaf, [Member, Editor], explain: false).Chain);
        Assert.Null(BaselineCompiler.Chain(site, Leaf with { IsActive = false }, [Member, Editor]).Chain);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Neither_policy_accepts_a_broken_chain_or_a_root_without_roles(bool strict)
    {
        bool Allows(params TablePermission[] permissions) => BaselineCompiler.Chain(Model(strict, permissions), Leaf, [Editor, Member]).Chain is not null;
        Assert.False(Allows(Root with { Roles = [] }, Middle, Leaf));
        Assert.False(Allows(Root, Middle with { IsActive = false }, Leaf));
        Assert.False(Allows(Root, Middle with { Fault = "unsupported" }, Leaf));
        Assert.False(Allows(Root, Leaf));
        Assert.False(Allows(Root, Middle with { Parent = Leaf.Id }, Leaf));
    }
}
