using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Who may follow which scope of the live stream. Many of them are asked together.</summary>
public sealed class ScopeTests : IAsyncLifetime
{
    private readonly Evaluator _evaluator = new();
    private AccessWorld _world = null!;
    private Guid _ada, _ben;
    private readonly List<Guid> _own = [], _foreign = [];

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(
            p =>
            {
                p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline()).OnSites("customers").SharedWith("enhanced");
                p.Scope("task").OnRecord("smp_task").Allow(Rule.Path("tasks"));
                p.Scope("tag").OnRecord("smp_tag").Allow(Rule.Custom<Evaluator>());
                p.Scope("room").WithoutRecord("A chat room of the consumer.").Allow(Rule.Custom<Evaluator>());
                p.Scope("partners").WithoutRecord("Only there.").Allow(Rule.SignedIn()).OnSites("partners");
            },
            [new PortalPlan("customers"), new PortalPlan("partners"), new PortalPlan("enhanced", DataModel.Enhanced, "Enhanced")], PathTests.Settings("tasks", "read", "smp_task via smp_contactid"),
            services: services => services.AddSingleton(_evaluator));
        var d = _world.Dataverse;
        var role = _world.Site.Role("Agent");
        _world.Site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
        _ada = _world.Contact(null, null, role);
        _ben = _world.Contact(null, null, role);
        for (var i = 0; i < 20; i++)
        {
            _own.Add(d.Add("smp_case", new { smp_title = $"own {i}", smp_contactid = _ada }));
            _foreign.Add(d.Add("smp_case", new { smp_title = $"foreign {i}", smp_contactid = _ben }));
        }
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private async Task<IReadOnlyList<ScopeAnswer>> AskAsync(Guid? contact, string site, params (string Scope, string Key)[] keys)
    {
        var scopes = _world.Get<Registrations>().Scopes;
        return await _world.Access.DecideScopesAsync(
            _world.Call(null, contact, null, site, CallKind.Stream), [.. keys.Select(key => (scopes[key.Scope], new ScopeKey(key.Key)))], TimeSpan.FromMinutes(1), null, AccessWorld.Token);
    }

    [Fact]
    public async Task Forty_rows_are_decided_with_one_request_and_in_order()
    {
        var keys = _own.Zip(_foreign).SelectMany(pair => new[] { pair.First, pair.Second }).Append(Guid.CreateVersion7()).Select(id => ("case", id.ToString("D"))).ToArray();
        await AskAsync(_ada, "customers", keys[0]);
        IReadOnlyList<ScopeAnswer> answers = [];
        Assert.Equal(1, await _world.Dataverse.Requests.CountDuringAsync(async () => answers = await AskAsync(_ada, "customers", keys)));
        Assert.Equal(41, answers.Count);
        for (var i = 0; i < 41; i++) Assert.Equal(i < 40 && i % 2 == 0 ? ScopeAnswer.Allowed : ScopeAnswer.Refused, answers[i]);
    }

    /// <summary>The receiver is checked with his own roles and on his own site, also when the event comes from another one.</summary>
    [Fact]
    public async Task Each_site_checks_its_own_receivers()
    {
        var key = ("case", _own[0].ToString("D"));
        Assert.Equal([ScopeAnswer.Refused], await AskAsync(_ada, "partners", key));
        Assert.Equal([ScopeAnswer.Refused], await AskAsync(_ada, "enhanced", key));
        var site = _world.Sites["enhanced"];
        var role = site.Role("Agent");
        site.Assign(_ada, role);
        site.MapUser(_ada);
        site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
        _world.Get<AccessFacts>().ClearAll();
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused], await AskAsync(_ada, "enhanced", key, ("case", _foreign[0].ToString("D"))));
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused], (IEnumerable<ScopeAnswer>)[.. await AskAsync(_ada, "partners", ("partners", "x")), .. await AskAsync(_ada, "customers", ("partners", "x"))]);
    }

    [Fact]
    public async Task Paths_evaluators_and_keys_are_decided_one_by_one()
    {
        var d = _world.Dataverse;
        Guid mine = d.Add("smp_task", new { smp_name = "mine", smp_contactid = _ada }), other = d.Add("smp_task", new { smp_name = "other" }), tag = d.Add("smp_tag", new { smp_name = "tag" }), second = d.Add("smp_tag", new { smp_name = "second" });
        _evaluator.Answer = (question, _) => Task.FromResult(question.RecordId == tag || question.ScopeKey == "kitchen" ? AccessAnswer.Allow() : AccessAnswer.Deny("not this one"));
        Assert.Equal(
            [ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Refused],
            await AskAsync(_ada, "customers", ("task", $"{mine:D}"), ("task", $"{other:D}"), ("tag", $"{tag:D}"), ("tag", $"{second:D}"), ("room", "kitchen"), ("room", "cellar"), ("case", "not-an-ID")));
        Assert.All(_evaluator.Asked, question => Assert.Null(question.Input));
        // A row that the evaluator allows and that does not exist is refused.
        _evaluator.Gives(AccessAnswer.Allow());
        Assert.Equal([ScopeAnswer.Refused], await AskAsync(_ada, "customers", ("tag", $"{Guid.CreateVersion7():D}")));
        // For a contact who is not active nobody is asked.
        var asked = _evaluator.Asked.Count;
        Assert.Equal([ScopeAnswer.Refused, ScopeAnswer.Refused], await AskAsync(d.Add("contact", new { firstname = "Gone", statecode = 1, statuscode = 2 }), "customers", ("room", "kitchen"), ("tag", $"{tag:D}")));
        Assert.Equal(asked, _evaluator.Asked.Count);
        // A visitor has only the rules of the consumer.
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Refused], await AskAsync(null, "customers", ("room", "kitchen"), ("task", $"{mine:D}"), ("case", $"{_own[0]:D}")));
    }

    /// <summary>"Cannot ask" is another answer than "no", and only for the scopes that it concerns.</summary>
    [Fact]
    public async Task An_outage_is_no_refusal()
    {
        await AskAsync(_ada, "customers", ("case", $"{_own[0]:D}"));
        _evaluator.Answer = (_, _) => throw new PortaqorException(ErrorCode.Unavailable, "away");
        _world.Dataverse.Faults.On("smp_case", Fault.Error(500, "0x80040216", "a fault"));
        // An existing grant lasts until invalidated. Then the outage must hold the scope.
        Assert.Equal([ScopeAnswer.Allowed], await AskAsync(_ada, "customers", ("case", $"{_own[0]:D}")));
        _world.Access.AccessChanged(_world.Environment(), "smp_case", _own[0], ["smp_contactid"]);
        Assert.Equal([ScopeAnswer.Unknown, ScopeAnswer.Unknown, ScopeAnswer.Refused], await AskAsync(_ada, "customers", ("case", $"{_own[0]:D}"), ("room", "kitchen"), ("partners", "x")));
        _world.Dataverse.Faults.Clear();

        // Nothing at all is known about this contact.
        _world.Get<AccessFacts>().ClearAll();
        _world.Dataverse.Faults.On("contact", Fault.Error(500, "0x80040216", "a fault"));
        Assert.Equal([ScopeAnswer.Unknown], await AskAsync(_ada, "customers", ("case", $"{_own[0]:D}")));
        _world.Dataverse.Faults.Clear();
        Assert.Equal([ScopeAnswer.Allowed], await AskAsync(_ada, "customers", ("case", $"{_own[0]:D}")));
        _evaluator.Answer = (_, _) => throw new InvalidOperationException("broken");
        Assert.Equal([ScopeAnswer.Refused], await AskAsync(_ada, "customers", ("room", "kitchen")));
        // No answer in time is no answer.
        _evaluator.Answer = (_, _) => throw new TimeoutException();
        Assert.Equal([ScopeAnswer.Unknown], await AskAsync(_ada, "customers", ("room", "kitchen")));
    }
}
