using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>An evaluator whose answer the test chooses.</summary>
internal sealed class Evaluator : IAccessEvaluator
{
    public Func<AccessQuestion, CancellationToken, Task<AccessAnswer>> Answer { get; set; } = (_, _) => Task.FromResult(AccessAnswer.Deny("not chosen"));

    public List<AccessQuestion> Asked { get; } = [];

    public void Gives(AccessAnswer answer) => Answer = (_, _) => Task.FromResult(answer);

    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        lock (Asked) Asked.Add(question);
        return Answer(question, cancellationToken);
    }
}

/// <summary>Rules and how they combine, for one row, lists and rows that a rule finds.</summary>
public sealed class RuleTests : IAsyncLifetime
{
    private readonly Evaluator _evaluator = new();
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private PowerPagesSite _site = null!;
    private Guid _role, _ada, _mine, _other, _third;

    /// <summary>The most frequent question of staff: has the contact no access, or is the record closed?</summary>
    [Fact]
    public async Task A_refusal_names_the_part_of_the_rule_that_refused()
    {
        var both = Ask.Rules(Rule.All(Rule.Baseline(), Rule.Custom<Evaluator>()), Privilege.Read);
        _evaluator.Gives(AccessAnswer.Allow());
        Assert.True((await _world.DecideAsync(both, _ada, _mine)).IsAllowed);
        var access = (await _world.DecideAsync(both, _ada, _other)).Reason!;
        Assert.Contains("the part 'baseline", access, StringComparison.Ordinal);

        _evaluator.Gives(AccessAnswer.Deny("The case is closed."));
        var closed = (await _world.DecideAsync(both, _ada, _mine)).Reason!;
        Assert.Contains("The case is closed.", closed, StringComparison.Ordinal);

        _evaluator.Gives(AccessAnswer.AllowOnly(_third));
        var filtered = (await _world.DecideAsync(both, _ada, _mine)).Reason!;
        Assert.Contains("Evaluator does not name", filtered, StringComparison.Ordinal);
        Assert.Equal(3, new[] { access, closed, filtered }.Distinct().Count());

        Assert.Equal("Refused fields: section.", PortaqorException.InvalidField("section", "Unknown section.").Message);
    }

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(settings: new() { ["Portaqor:Limits:Evaluator"] = "00:00:01" }, services: services => services.AddSingleton(_evaluator));
        (_d, _site) = (_world.Dataverse, _world.Site);
        _role = _site.Role("Agent");
        _site.Permission("own", "smp_case", Scope.Contact, Rights.Read | Rights.Write, [_role], "smp_contact_smp_case");
        _ada = _world.Contact(null, null, _role);
        _mine = _d.Add("smp_case", new { smp_title = "mine", smp_contactid = _ada });
        _other = _d.Add("smp_case", new { smp_title = "other" });
        _third = _d.Add("smp_case", new { smp_title = "third" });
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    /// <summary>Each part allows, denies or fails. A failure counts as "no" and never as "yes".</summary>
    [Fact]
    public async Task All_and_any_follow_the_truth_table_with_allow_deny_and_error()
    {
        var allow = Rule.SignedIn();
        var deny = Rule.Roles("Nobody has this role");
        var error = Rule.Custom<Evaluator>();
        _evaluator.Answer = (_, _) => throw new InvalidOperationException("broken");
        (Rule Rule, bool? Value)[] parts = [(allow, true), (deny, false), (error, null)];

        foreach (var (first, a) in parts)
        {
            foreach (var (second, b) in parts)
            {
                var all = a is true && b is true;
                var any = a is true || b is true;
                Assert.Equal(all, await _world.MayAsync(Privilege.Read, _ada, _other, Rule.All(first, second)));
                Assert.Equal(any, await _world.MayAsync(Privilege.Read, _ada, _other, Rule.Any(first, second)));
                Assert.Equal(all ? 3 : 0, (await _world.ListAsync(_ada, Rule.All(first, second)))?.Count ?? 0);
                Assert.Equal(any ? 3 : 0, (await _world.ListAsync(_ada, Rule.Any(first, second)))?.Count ?? 0);
                Assert.Equal(all && any, await _world.MayAsync(Privilege.Read, _ada, _other, Rule.All(Rule.Any(first, second), Rule.All(first, second))));
            }
        }
    }

    [Fact]
    public void There_is_no_negation_in_the_public_API() =>
        Assert.Equal(["Advised", "All", "Any", "Baseline", "Callers", "Custom", "MayCreate", "MayCreate", "Owner", "Path", "Roles", "SignedIn", "Systems", "Where", "WhereRow"],
            typeof(Rule).GetMethods().Where(method => method.IsStatic).Select(method => method.Name).Order());

    [Fact]
    public async Task An_evaluator_works_alone_and_combined()
    {
        var custom = Rule.Custom<Evaluator>();

        _evaluator.Gives(AccessAnswer.Allow());
        Assert.True(await _world.MayAsync(Privilege.Write, _ada, _other, custom));
        var question = _evaluator.Asked[^1];
        Assert.Equal(("smp_case", _other, new Originator(OriginatorKind.Contact, _ada), "customers"), (question.Table, question.RecordId, question.Originator, question.Site.Name));
        Assert.True(question.Privilege.HasFlag(Privilege.Write));
        // "Allow" names no rows, so it says nothing about a list.
        Assert.Null(await _world.ListAsync(_ada, custom));

        _evaluator.Gives(AccessAnswer.AllowOnly(_other, _third));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _other, custom));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, custom));
        Assert.Equal([_other, _third], (await _world.ListAsync(_ada, custom))!);
        Assert.Equal([_mine, _other, _third], (await _world.ListAsync(_ada, Rule.Any(Rule.Baseline(), custom)))!);
        Assert.Empty((await _world.ListAsync(_ada, Rule.All(Rule.Baseline(), custom)))!);
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _other, Rule.All(Rule.Baseline(), custom)));

        _evaluator.Gives(AccessAnswer.AllowOnly(_mine, _third));
        Assert.Equal([_mine], (await _world.ListAsync(_ada, Rule.All(Rule.Baseline(), custom)))!);
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.All(Rule.Baseline(), custom)));

        _evaluator.Gives(AccessAnswer.AllowAll());
        Assert.Equal(3, (await _world.ListAsync(_ada, custom))!.Count);
        Assert.Equal([_mine], (await _world.ListAsync(_ada, Rule.All(Rule.Baseline(), custom)))!);
        // It is an answer for lists only.
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _other, custom));

        _evaluator.Gives(AccessAnswer.AllowOnly());
        Assert.Empty(await _world.ListAsync(_ada, custom) ?? []);
        _evaluator.Gives(AccessAnswer.Deny("the external system says no"));
        Assert.Null(await _world.ListAsync(_ada, custom));
        Assert.Contains("the external system says no", (await _world.DecideAsync(Ask.Rules(custom, Privilege.Read), _ada, _mine)).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_evaluator_that_fails_or_answers_late_or_wrongly_never_allows()
    {
        var custom = Rule.Custom<Evaluator>();
        var never = new TaskCompletionSource<AccessAnswer>();
        using var release = new CancellationTokenSource();
        var resume = release.Token;
        // Keep the evaluator blocked before it can return a task, even after its own budget expires.
        Task<AccessAnswer> Block()
        {
            using var gate = new ManualResetEventSlim();
            using var registration = resume.Register(gate.Set);
            if (!gate.Wait(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken))
                throw new InvalidOperationException("The caller stayed blocked after the evaluator deadline.");
            return Task.FromResult(AccessAnswer.AllowOnly(_other));
        }
        // Without an answer nobody can tell: nothing is allowed, and the caller hears that it is an outage.
        (string Name, bool IsRefusal, Func<AccessQuestion, CancellationToken, Task<AccessAnswer>> Answer)[] broken =
        [
            ("throws at once", true, (_, _) => throw new InvalidOperationException("secret detail")),
            ("fails later", true, async (_, _) => { await Task.Yield(); throw new HttpRequestException("away"); }),
            ("is cancelled", false, (_, _) => Task.FromCanceled<AccessAnswer>(new CancellationToken(true))),
            ("has its own limit", false, (_, _) => Task.FromException<AccessAnswer>(new TimeoutException("late"))),
            ("gives null", true, (_, _) => Task.FromResult<AccessAnswer>(null!)),
            ("has no task", true, (_, _) => null!),
            ("names an empty ID", true, (_, _) => Task.FromResult(AccessAnswer.AllowOnly(_other, Guid.Empty))),
            ("names too many", true, (_, _) => Task.FromResult(AccessAnswer.AllowOnly([_other, .. Enumerable.Range(0, 500).Select(_ => Guid.CreateVersion7())]))),
            ("never answers", false, (_, _) => never.Task),
            ("answers too late", false, async (_, _) => { await Task.Delay(1500, CancellationToken.None); return AccessAnswer.AllowOnly(_other); }),
            ("blocks its thread", false, (_, _) => Block()),
        ];
        try
        {
            await Task.WhenAll(broken.Select(CheckAsync));
        }
        finally
        {
            await release.CancelAsync();
        }

        async Task CheckAsync((string Name, bool IsRefusal, Func<AccessQuestion, CancellationToken, Task<AccessAnswer>> Answer) entry)
        {
            // Each one has its own evaluator, because they wait at the same time.
            var evaluator = new Evaluator { Answer = entry.Answer };
            await using var world = await AccessWorld.StartAsync(settings: new() { ["Portaqor:Limits:Evaluator"] = "00:00:01" }, services: services => services.AddSingleton(evaluator));
            var ada = world.Contact();
            var mine = world.Dataverse.Add("smp_case", _other, new { smp_title = "other" });
            if (entry.IsRefusal)
            {
                Assert.False(await world.MayAsync(Privilege.Read, ada, mine, custom), entry.Name);
                Assert.True(await world.ListAsync(ada, custom) is null or { Count: 0 }, entry.Name);
                Assert.False(await world.MayAsync(Privilege.Read, ada, mine, Rule.All(Rule.SignedIn(), custom)), entry.Name);
            }
            else
            {
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => world.MayAsync(Privilege.Read, ada, mine, custom))).Code);
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => world.ListAsync(ada, custom))).Code);
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => world.MayAsync(Privilege.Read, ada, mine, Rule.All(Rule.SignedIn(), custom)))).Code);
            }

            // Next to a rule that allows, only that one counts.
            Assert.True(await world.MayAsync(Privilege.Read, ada, mine, Rule.Any(custom, Rule.SignedIn())), entry.Name);
        }
    }

    /// <summary>An evaluator that says "I cannot ask" is no refusal, or a stream would tell the browser that access has ended.</summary>
    [Fact]
    public async Task An_outage_that_an_evaluator_reports_is_no_refusal_unless_another_rule_allows()
    {
        var custom = Rule.Custom<Evaluator>();
        _evaluator.Answer = (_, _) => throw new PortaqorException(ErrorCode.Unavailable, "The other system is away.");

        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.MayAsync(Privilege.Read, _ada, _other, custom))).Code);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.ListAsync(_ada, custom))).Code);
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.Any(custom, Rule.Baseline())));
        // A "no" that does not depend on it stays a "no".
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.All(Rule.Roles("Nobody"), custom)));
    }

    [Fact]
    public async Task For_a_visitor_only_a_rule_of_the_consumer_can_allow()
    {
        _site.Permission("for visitors", "smp_case", Scope.Global, Rights.Read, [_site.AnonymousUsers]);
        var custom = Rule.Custom<Evaluator>();
        _evaluator.Gives(AccessAnswer.Deny("wrong postcode"));
        foreach (var rule in new[] { Rule.Baseline(), Rule.SignedIn(), Rule.Roles("Agent"), Rule.Roles("Anonymous Users"), Rule.Owner(), Rule.Systems(), Rule.Callers("warehouse"), custom })
        {
            Assert.False(await _world.MayAsync(Privilege.Read, null, _mine, rule));
            Assert.False(await _world.MayAsync(Privilege.Read, null, _mine, Rule.Any(rule, custom)));
            Assert.Null(await _world.ListAsync(null, rule));
        }

        _evaluator.Gives(AccessAnswer.AllowOnly(_mine));
        Assert.True(await _world.MayAsync(Privilege.Read, null, _mine, Rule.Any(Rule.Baseline(), custom)));
        Assert.False(await _world.MayAsync(Privilege.Read, null, _other, Rule.Any(Rule.Baseline(), custom)));
        Assert.False(await _world.MayAsync(Privilege.Read, null, _mine, Rule.All(Rule.SignedIn(), custom)));
    }

    [Fact]
    public async Task Systems_and_schedules_pass_only_the_rule_for_them()
    {
        var system = new Originator(OriginatorKind.System, Name: "warehouse");
        async Task<bool> MayAsync(Rule rule, Originator who) => (await _world.DecideAsync(Ask.Rules(rule, Privilege.Read), null, _mine, originator: who)).IsAllowed;

        Assert.True(await MayAsync(Rule.Systems(), system));
        Assert.True(await MayAsync(Rule.Systems(), new Originator(OriginatorKind.Schedule, Name: "night")));
        Assert.False(await MayAsync(Rule.Systems(), new Originator(OriginatorKind.Contact, _ada)));
        var warehouse = Rule.Callers("warehouse");
        Assert.True(await MayAsync(Rule.All(Rule.Systems(), warehouse), system));
        Assert.False(await MayAsync(warehouse, system with { Name = "Warehouse" }));
        Assert.False(await MayAsync(warehouse, new Originator(OriginatorKind.Schedule, Name: "warehouse")));
        Assert.False(await MayAsync(Rule.SignedIn(), system));
        Assert.False(await MayAsync(Rule.Baseline(), system));
        Assert.False(await MayAsync(Rule.Owner(), system));
    }

    /// <summary>A row that nobody named: the rule must find exactly one.</summary>
    [Fact]
    public async Task A_rule_that_finds_the_row_must_name_exactly_one()
    {
        var custom = Rule.Custom<Evaluator>();
        async Task<Decision> FindAsync(Rule rule) => await _world.DecideAsync(Ask.Rules(rule, Privilege.Read, target: TargetKind.FoundRecord), _ada);

        _evaluator.Gives(AccessAnswer.AllowOnly(_other));
        Assert.Equal(_other, (await FindAsync(custom)).Row!.Id);
        Assert.Equal(_other, (await FindAsync(Rule.All(Rule.SignedIn(), custom))).Row!.Id);
        // Found, and still the permissions must allow it.
        Assert.False((await FindAsync(Rule.All(Rule.Baseline(), custom))).IsAllowed);

        foreach (var answer in new[] { AccessAnswer.Allow(), AccessAnswer.AllowAll(), AccessAnswer.AllowOnly(), AccessAnswer.AllowOnly(_mine, _other), AccessAnswer.AllowOnly(Guid.CreateVersion7()) })
        {
            _evaluator.Gives(answer);
            Assert.False((await FindAsync(custom)).IsAllowed);
        }

        // Any row of the contact would do, so none is meant.
        Assert.False((await FindAsync(Rule.Baseline())).IsAllowed);
        Assert.False((await FindAsync(Rule.SignedIn())).IsAllowed);
    }

    /// <summary>An evaluator is asked once for each decision, whatever the rule and the privileges look like.</summary>
    [Fact]
    public async Task An_evaluator_is_asked_once_and_never_remembered()
    {
        var custom = Rule.Custom<Evaluator>();
        _evaluator.Gives(AccessAnswer.Allow());
        await _world.DecideAsync(Ask.Rules(Rule.Any(Rule.All(custom, Rule.Baseline()), custom), Privilege.Read | Privilege.Write | Privilege.Append), _ada, _other);
        Assert.Single(_evaluator.Asked);

        _evaluator.Gives(AccessAnswer.Deny("no longer"));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _other, custom));
        Assert.Equal(2, _evaluator.Asked.Count);
    }

    /// <summary>What a rule has already refused is never sent to an evaluator, which may tell another system about the row.</summary>
    [Fact]
    public async Task An_evaluator_is_not_asked_after_a_refusal()
    {
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _other, Rule.All(Rule.Roles("Nobody"), Rule.Custom<Evaluator>())));
        Assert.False(await _world.MayAsync(Privilege.Read, Guid.CreateVersion7(), _other, Rule.Custom<Evaluator>()));
        Assert.Empty(_evaluator.Asked);
    }

    [Fact]
    public async Task A_missing_row_and_a_foreign_row_have_the_same_answer_and_a_missing_role_is_told_apart()
    {
        var rules = Ask.Rules(Rule.Baseline(), Privilege.Read);
        var missing = await _world.DecideAsync(rules, _ada, Guid.CreateVersion7());
        var foreign = await _world.DecideAsync(rules, _ada, _other);
        Assert.Equal((false, missing.Reason, true), (foreign.IsAllowed, foreign.Reason, foreign.NoRow));
        Assert.True(missing.NoRow);
        Assert.Null(foreign.Row);
        Assert.Null(foreign.Access);

        // Only then may a repeated request get its old answer. Without the role it does not.
        _site.Unassign(_ada, _role);
        _world.Get<AccessFacts>().ClearAll();
        Assert.False((await _world.DecideAsync(rules, _ada, _mine)).NoRow);
    }

    [Fact]
    public async Task A_question_without_a_row_or_privilege_is_refused()
    {
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, Guid.Empty, Rule.SignedIn()));
        Assert.False((await _world.DecideAsync(Ask.Rules(Rule.SignedIn(), Privilege.Read), _ada)).IsAllowed);
        Assert.False(await _world.MayAsync(Privilege.None, _ada, _mine, Rule.SignedIn()));
        Assert.False(await _world.MayAsync((Privilege)64, _ada, _mine, Rule.SignedIn()));
        Assert.False(await _world.MayAsync(Privilege.Read | (Privilege)64, _ada, _mine, Rule.Baseline()));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _mine, Rule.SignedIn(), "smp_missing"));
    }
}
