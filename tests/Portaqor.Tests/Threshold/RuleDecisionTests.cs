using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Threshold;
using Reference = Portaqor.Calls.Reference;

namespace Portaqor.Tests.Threshold;

public sealed class RuleDecisionTests
{
    private static readonly Guid Contact = Guid.NewGuid(), Id = Guid.NewGuid();
    private readonly PredicateTests.Connection _connection = new(() => [Id]);
    private readonly Evaluator _evaluator = new();

    [Fact]
    public void Names_for_evaluators_and_notifications_match_the_roles_that_can_be_checked_by_name()
    {
        var site = Assert.Single(TestModel.Create().Require().Sites.Sites);
        var manager = new WebRole(Guid.NewGuid(), "Manager", true, false, false);
        var agent = new WebRole(Guid.NewGuid(), "Agent", true, false, false);
        var everyone = new WebRole(Guid.NewGuid(), "Members", true, true, false);
        var model = new SiteModel(site, SiteStorage.Standard, null,
        [
            manager, agent, everyone,
            manager with { Id = Guid.NewGuid(), Name = " manager " },
            agent with { Id = Guid.NewGuid(), Name = "AGENT", IsActive = false },
        ], [], false);

        IReadOnlySet<Guid> assigned = model.RolesOf([manager.Id, agent.Id]);
        Assert.Contains(manager.Id, assigned); // Table permissions still refer to the ID.
        Assert.False(model.HasRole(assigned, "Manager"));
        Assert.False(model.HasRole(assigned, "agent"));
        Assert.True(model.HasRole(assigned, "Agent"));
        var names = model.NamesOf(assigned);
        Assert.Equal(["Agent", "Members"], names);
        if (names is IList<string> list) Assert.Throws<NotSupportedException>(() => list[0] = "Manager");
        Assert.Equal(["Members"], model.NamesOf(model.RolesOf([])));
    }

    [Fact]
    public void Shared_roles_belong_to_one_contact_snapshot_and_one_site_model()
    {
        var site = Assert.Single(TestModel.Create().Require().Sites.Sites);
        var role = new WebRole(Guid.NewGuid(), "Agent", true, false, false);
        var original = new SiteModel(site, SiteStorage.Standard, null, [role], [], false);
        var disabled = new SiteModel(site, SiteStorage.Standard, null, [role with { IsActive = false }], [], false);
        var contact = new ContactFacts { IsActive = true, AssignedRoles = [role.Id] };

        var resolved = original.Resolve(contact);
        Assert.Equal(["Agent"], resolved.Names);
        Assert.Same(resolved, original.Resolve(contact));
        Assert.Empty(disabled.Resolve(contact).Ids);
        Assert.Empty(original.Resolve(contact with { IsActive = false }).Ids);
        Assert.Empty(original.Resolve(contact with { AssignedRoles = [] }).Ids);
    }

    [Fact]
    public void An_unreadable_role_cannot_grant_access_to_every_signed_in_contact()
    {
        var site = Assert.Single(TestModel.Create().Require().Sites.Sites);
        var unreadable = new WebRole(Guid.NewGuid(), "Broken", true, true, false) { IsUnreadable = true };
        var model = new SiteModel(site, SiteStorage.Standard, null, [unreadable], [], false);
        Assert.Empty(model.RolesOf([]));
        Assert.Empty(model.RolesOf([unreadable.Id]));
    }

    [Fact]
    public async Task A_broken_role_link_is_not_an_overridable_absence_of_rights()
    {
        var rule = Rule.Any(Rule.Roles("Other"), Rule.Advised<Evaluator>(Rule.Baseline()));
        _evaluator.Result = AccessAnswer.Allow();
        var answer = await AskAsync(rule, missingRole: true);
        Assert.True(answer.IsRefusal);
        Assert.Empty(_evaluator.Asked);
        Assert.Empty(_connection.Asked);
    }

    [Fact]
    public async Task Identical_row_checks_for_several_rights_share_one_lookup_only_within_the_question()
    {
        var rule = Rule.All(Rule.Roles("Agent"), Rule.Advised<Evaluator>(Rule.Baseline()));
        for (var i = 1; i <= 2; i++)
        {
            var answer = await AskAsync(rule);
            Assert.False(answer.IsNothing);
            Assert.Equal(AdviceOutcome.Allowed, _evaluator.Asked[^1].Advice!.Outcome);
            Assert.Equal(i, _connection.Asked.Count);
            Assert.Equal(i, _evaluator.Asked.Count);
        }
    }

    [Fact]
    public async Task Each_evaluator_gets_its_own_snapshot_of_the_write()
    {
        var rule = Rule.All(Rule.Advised<Evaluator>(Rule.Baseline()), Rule.Custom<Evaluator>());
        _evaluator.Result = AccessAnswer.Allow();
        int[] values = [1, 2];
        var changes = new Dictionary<string, object?> { ["choices"] = values };
        Assert.False((await AskAsync(rule, changes: changes)).IsNothing);
        Assert.Equal(2, _evaluator.Asked.Count);
        changes.Add("stamp", Contact);
        var first = _evaluator.Asked[0].Changes!;
        var second = _evaluator.Asked[1].Changes!;
        Assert.Single(first);
        Assert.Single(second);
        Assert.IsType<int[]>(first["choices"])[0] = 3;
        Assert.Equal(1, values[0]);
        Assert.Equal(1, Assert.IsType<int[]>(second["choices"])[0]);
    }

    private async Task<RuleAnswer> AskAsync(Rule rule, bool missingRole = false, IReadOnlyDictionary<string, object?>? changes = null)
    {
        var model = TestModel.Create().Require();
        var site = Assert.Single(model.Sites.Sites);
        var role = new WebRole(Guid.NewGuid(), "Agent", true, true, false);
        var permission = new TablePermission
        {
            Id = Guid.NewGuid(), Name = "cases", Table = "case", IsActive = true, Scope = PermissionScope.Global,
            Roles = [missingRole ? Guid.NewGuid() : role.Id], Privileges = Privilege.Read | Privilege.Write,
        };
        var portal = new SiteModel(site, SiteStorage.Standard, null, [role], [permission], false);
        using var services = new ServiceCollection().AddSingleton(_evaluator).BuildServiceProvider();
        var factory = new CallFactory(null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, NullLoggerFactory.Instance);
        var call = factory.Create(new CallStart
        {
            Kind = CallKind.Operation, Name = "operation test", Site = site, Originator = new Originator(OriginatorKind.Contact, Contact),
            Reference = Reference.New(), Services = services,
        });
        var caller = new Caller
        {
            Call = call, ContactId = Contact, Contact = new ContactFacts { IsActive = true }, Model = portal,
            Purpose = DataversePurpose.Pages, MaxAge = TimeSpan.Zero, Roles = portal.SignedInRoles, RoleNames = portal.NamesOf(portal.SignedInRoles),
        };
        var catalog = new PredicateTests.Catalog();
        var runner = new EvaluatorRunner(model.Settings, new Redactor(model.Settings), TimeProvider.System, NullLogger<EvaluatorRunner>.Instance);
        var reader = new RuleReader(null!, new BaselineCompiler(catalog, new RecordFilterParser(catalog)), null!, runner, catalog, TimeProvider.System, new QueryPlanner(_connection, catalog), _connection, () => throw new NotSupportedException());
        return await reader.AskAsync(new RuleQuestion
        {
            Caller = caller, Kind = TargetKind.Record, RecordId = Id, Table = "case", Privileges = Privilege.Read | Privilege.Write, Rule = rule, Changes = changes,
        }, TestContext.Current.CancellationToken);
    }

    private sealed class Evaluator : IAccessEvaluator
    {
        public AccessAnswer Result { get; set; } = AccessAnswer.FollowRule();

        public List<AccessQuestion> Asked { get; } = [];

        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
        {
            Asked.Add(question);
            return Task.FromResult(Result);
        }
    }
}
