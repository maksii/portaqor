namespace Portaqor.Tests;

public sealed class RuleTests
{
    [Fact]
    public void An_empty_or_incomplete_list_of_rules_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Rule.All());
        Assert.Throws<ArgumentException>(() => Rule.Any());
        Assert.Throws<ArgumentException>(() => Rule.All(Rule.SignedIn(), null!));
        Assert.Throws<ArgumentNullException>(() => Rule.Any(null!));
        Assert.Throws<ArgumentException>(() => Rule.Roles());
        Assert.Throws<ArgumentException>(() => Rule.Roles("Manager", " "));
        Assert.Throws<ArgumentException>(() => Rule.Path(""));
    }

    [Fact]
    public void Advice_needs_a_supported_non_recursive_rule()
    {
        Assert.Throws<ArgumentNullException>(() => Rule.Advised<Check>(null!));
        foreach (var rule in new[] { Rule.SignedIn(), Rule.Systems(), Rule.Callers("warehouse"), Rule.Owner(), Rule.Custom<Check>(), Rule.Advised<Check>(Rule.Baseline()), Rule.All(Rule.Baseline()) })
            Assert.Throws<ArgumentException>(() => Rule.Advised<Check>(rule));
        var advised = Rule.Advised<Check>(Rule.Path("branch"));
        Assert.True(advised.Contains<CustomRule>());
        Assert.True(advised.Contains<PathRule>());
        Assert.Equal("advised(Check, path(branch))", advised.ToString());
    }

    private sealed class Check : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.FollowRule());
    }

    [Fact]
    public void A_rule_reads_like_its_declaration()
    {
        var rule = Rule.Any(Rule.Baseline(), Rule.All(Rule.Path("region"), Rule.Roles("Manager", "Clerk")), Rule.Systems());

        Assert.Equal("any(baseline, all(path(region), roles(Manager, Clerk)), systems)", rule.ToString());
        Assert.True(rule.Contains<RolesRule>());
        Assert.False(rule.Contains<OwnerRule>());
    }
}
