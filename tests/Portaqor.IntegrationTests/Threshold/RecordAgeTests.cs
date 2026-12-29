using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Permission-only calls on one record, with a scope on the same row.</summary>
public sealed class RecordAgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly Evaluator _evaluator = new();
    private AccessWorld _world = null!;
    private Guid _ada, _ben, _row;

    private static Rule RuleOf() => Rule.All(Rule.Baseline(), Rule.Where("statecode = 0"), Rule.Custom<Evaluator>());

    private static void Register(PortaqorBuilder p)
    {
        p.Scope("case").OnRecord("smp_case").Allow(RuleOf()).MaxDecisionAge(Minute).TrackPresence(includeContactIds: true, announceChanges: true);
        foreach (var seconds in new[] { 10, 60 })
            p.Scope($"pace{seconds}").OnRecord("smp_case").Allow(RuleOf()).MaxDecisionAge(TimeSpan.Zero).RecheckEvery(TimeSpan.FromSeconds(seconds));
        foreach (var name in new[] { "snapshot", "chat" })
            p.Operation<CaseInput, None>(name).OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .ReadOnly().Allow(RuleOf()).Handle((_, _, _) => Task.FromResult(None.Value));
        p.Operation<CaseInput, None>("title").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
            .ReadOnly().Reads("smp_title").Allow(RuleOf()).Handle((_, _, _) => Task.FromResult(None.Value));
        p.Job<CaseInput, None>("fresh").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
            .MaxDecisionAge(TimeSpan.Zero).Allow(RuleOf()).Handle((_, _, _) => Task.FromResult(None.Value));
    }

    private Task<AccessWorld> InstanceAsync(AccessWorld? like = null) =>
        AccessWorld.StartAsync(Register, time: _clock, services: s => s.AddSingleton(_evaluator), like: like);

    public async ValueTask InitializeAsync()
    {
        _world = await InstanceAsync();
        var role = _world.Site.Role("Agent");
        _world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [role]);
        _ada = _world.Contact(null, null, role);
        _ben = _world.Contact(null, null, role);
        _row = _world.Dataverse.Add("smp_case", new { smp_title = "old" });
        _evaluator.Gives(AccessAnswer.Allow());
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    private int Reads => _world.Dataverse.Requests.For("smp_case").Count;

    private async Task<bool> ScopeAsync(Guid id, TimeSpan? age = null)
    {
        var scope = _world.Get<Registrations>().Scopes["case"];
        return (await _world.Access.DecideScopesAsync(_world.Call(null, id, kind: CallKind.Stream),
            [(scope, new ScopeKey($"{_row:D}"))], age ?? Minute, null, AccessWorld.Token))[0] == ScopeAnswer.Allowed;
    }

    [Fact]
    public async Task The_host_can_disable_record_grants_without_reloading_roles()
    {
        await using var world = await AccessWorld.StartAsync(Register, time: _clock, like: _world, services: s => s.AddSingleton(_evaluator),
            settings: new() { ["Portaqor:Decisions:MaxRecordAge"] = "00:00:00" });
        var scope = world.Get<Registrations>().Scopes["case"];
        for (var i = 0; i < 2; i++)
        {
            Assert.True(await world.IsAllowedAsync("snapshot", _ada, new CaseInput(_row)));
            Assert.Equal(ScopeAnswer.Allowed, Assert.Single(await world.Access.DecideScopesAsync(world.Call(null, _ada, kind: CallKind.Stream),
                [(scope, new ScopeKey($"{_row:D}"))], Minute, null, AccessWorld.Token)));
            Assert.Equal((i + 1) * 2, Reads);
        }

        Assert.Single(world.Dataverse.Requests.For("contact"));
    }

    [Fact]
    public async Task Each_call_and_scope_can_require_a_fresher_record_even_within_one_handler()
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            var rule = Rule.All(Rule.Baseline(), Rule.Where("statecode = 0"));
            p.Scope("fresh").OnRecord("smp_case").Allow(rule).MaxRecordAge(TimeSpan.Zero);
            p.Scope("normal").OnRecord("smp_case").Allow(rule);
            p.Operation<CaseInput, None>("normal").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .ReadOnly().Allow(rule).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<CaseInput, None>("strict").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .ReadOnly().MaxRecordAge(TimeSpan.FromSeconds(5)).Allow(rule).Handle((_, _, _) => Task.FromResult(None.Value));
        }, time: _clock, like: _world);
        var input = new CaseInput(_row);
        Assert.True(await world.IsAllowedAsync("normal", _ada, input));
        _clock.Advance(TimeSpan.FromSeconds(4));
        Assert.True(await world.IsAllowedAsync("strict", _ada, input));
        Assert.Equal(1, Reads);
        world.Dataverse.Update("smp_case", _row, new { statecode = 1 });
        _clock.Advance(TimeSpan.FromSeconds(2));
        var (call, decision) = await world.DecideAsync("normal", _ada, input);
        Assert.True(decision.IsAllowed);
        var scopes = new CallScopes(call, world.Get<Registrations>(), world.Access, Minute);
        var key = new ScopeKey($"{_row:D}");
        await scopes.AllowAsync(scopes.Find("normal"), key, AccessWorld.Token);
        Assert.Equal(1, Reads);
        var error = await Assert.ThrowsAsync<PortaqorException>(() => scopes.AllowAsync(scopes.Find("fresh"), key, AccessWorld.Token));
        Assert.Equal(ErrorCode.Denied, error.Code);
        Assert.Equal(2, Reads);
        Assert.False(await world.IsAllowedAsync("strict", _ada, input));
        Assert.Equal(4, Reads); // The operation also asks which part of Rule.All refused the row.
    }

    [Fact]
    public async Task A_file_change_asks_its_scope_again_when_only_the_file_registration_requires_it()
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Scope("open").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.Where("statecode = 0")));
            p.Files("notes", "smp_case").Can(FileActions.Delete).Allow(Rule.Baseline()).Notes(Rule.Baseline())
                .AnnounceChanges("open").MaxRecordAge(TimeSpan.Zero);
        }, time: _clock, like: _world);
        var registrations = world.Get<Registrations>();
        var scope = registrations.Scopes["open"];
        var key = new ScopeKey($"{_row:D}");
        var warm = await world.Access.DecideScopesAsync(world.Call(null, _ada, kind: CallKind.Stream), [(scope, key)], Minute, null, AccessWorld.Token);
        Assert.Equal(ScopeAnswer.Allowed, Assert.Single(warm));
        world.Dataverse.Update("smp_case", _row, new { statecode = 1 });
        var (call, decision) = await world.DecideAsync("notes.delete", _ada, new Portaqor.Files.FileInput(_row, Guid.NewGuid()));
        Assert.True(decision.IsAllowed);
        var scopes = new CallScopes(call, registrations, world.Access, Minute);
        var error = await Assert.ThrowsAsync<PortaqorException>(() => scopes.AllowAsync(scope, key, AccessWorld.Token));
        Assert.Equal(ErrorCode.Denied, error.Code);
        Assert.Equal(3, Reads);
    }

    [Theory]
    [InlineData("record")]
    [InlineData("facts")]
    [InlineData("watch")]
    public async Task A_nested_job_check_cannot_reuse_a_grant_that_the_call_would_refuse(string route)
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Job<CaseInput, None>("strict").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .MaxDecisionAge(route == "facts" ? TimeSpan.Zero : Minute).MaxRecordAge(route == "facts" ? Minute : TimeSpan.Zero)
                .Allow(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<CaseInput, None>("watch").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .Allow(Rule.Baseline()).Watch(Rule.Baseline()).Handle((_, _, _) => Task.FromResult(None.Value));
        }, time: _clock, like: _world);
        var job = world.Get<Registrations>().Jobs["watch"];
        var warm = AccessRequest.ForStart(world.Call("watch", _ada, kind: CallKind.Job), job, new CaseInput(_row));
        Assert.True((await world.Access.DecideAsync(warm, AccessWorld.Token)).IsAllowed);
        world.Dataverse.Delete("smp_case", _row);
        var call = world.Call("strict", _ada, kind: CallKind.Job);
        var request = route == "watch"
            ? new AccessRequest { Call = call, Rules = job.Watch, RecordId = _row, MaxAge = Minute }
            : AccessRequest.ForStart(call, job, new CaseInput(_row));
        Assert.False((await world.Access.DecideAsync(request, AccessWorld.Token)).IsAllowed);
        Assert.Equal(route == "facts" ? TimeSpan.Zero : Minute, request.MaxAge);
        Assert.Equal(2, Reads);
    }

    [Fact]
    public async Task Shorter_stream_checks_hold_delivery_through_a_slow_answer()
    {
        await using var world = await AccessWorld.StartAsync(Register, time: _clock, like: _world, services: s => s.AddSingleton(_evaluator),
            settings: new() { ["Portaqor:Live:RecheckEvery"] = "00:00:03", ["Portaqor:Live:MaxDecisionAge"] = "00:00:00" });
        var streams = world.Get<LiveStreams>();
        var questions = world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = world.Call(null, _ada, kind: CallKind.Stream);
        var scope = world.Get<Registrations>().Scopes["case"];
        Question[] topics = [Question.AboutContact, Question.AboutScope(scope, new ScopeKey($"{_row:D}"))];
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        streams.Begin(stream, await questions.AskAsync(call, topics, Minute, AccessWorld.Token), null, []);
        Assert.Equal(1, Reads);
        _clock.Advance(TimeSpan.FromSeconds(3));
        var receiver = Assert.Single(streams.Tick());
        var askedAt = _clock.GetTimestamp();
        var answers = await questions.RecheckAsync(call, streams, receiver, Minute, AccessWorld.Token);
        Assert.Equal(2, Reads);
        _clock.Advance(TimeSpan.FromSeconds(2));
        streams.Tick();
        Assert.All(stream.Topics, topic => Assert.NotNull(topic.HeldFrom));
        _clock.Advance(TimeSpan.FromSeconds(3));
        streams.Apply(receiver, answers, askedAt);
        Assert.All(stream.Topics, topic => Assert.NotNull(topic.HeldFrom));
        Assert.Single(streams.Tick());
        streams.Remove(stream);

        var opening = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        var initial = await questions.AskAsync(call, topics, Minute, AccessWorld.Token);
        _clock.Advance(TimeSpan.FromSeconds(5));
        streams.Begin(opening, initial, null, []);
        Assert.All(opening.Topics, topic => Assert.NotNull(topic.HeldFrom));
        Assert.Single(streams.Tick());
        streams.Remove(opening);
    }

    [Theory]
    [InlineData("PortalUser")]
    [InlineData("Application")]
    public async Task Enhanced_checks_share_the_same_filtered_read_only_as_the_same_actor(string actAs)
    {
        await using var world = await AccessWorld.StartAsync(Register, time: _clock,
            portals: [new PortalPlan("customers", DataModel.Enhanced, "Enhanced", ActAs: actAs)], services: s => s.AddSingleton(_evaluator));
        var agent = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [agent]);
        var people = Enumerable.Range(0, 2).Select(_ => world.Contact(null, null, agent)).ToArray();
        var users = people.Select(person => world.Site.MapUser(person)).ToArray();
        var row = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var scope = world.Get<Registrations>().Scopes["case"];
        async Task<bool> OpenAsync(Guid person) =>
            (await world.Access.DecideScopesAsync(world.Call(null, person, kind: CallKind.Stream),
                [(scope, new ScopeKey($"{row:D}"))], Minute, null, AccessWorld.Token))[0] == ScopeAnswer.Allowed;

        foreach (var person in people)
        {
            var tabs = Enumerable.Range(0, 10).Select(i => i % 2 == 0 ? OpenAsync(person)
                : world.IsAllowedAsync("snapshot", person, new CaseInput(row)));
            Assert.All(await Task.WhenAll(tabs), accepted => Assert.True(accepted));
            Assert.True(await OpenAsync(person));
        }

        Assert.Equal(22, _evaluator.Asked.Count);
        var reads = world.Dataverse.Requests.For("smp_case");
        Assert.Equal(2, reads.Count);
        var app = world.Dataverse.Applications.Single(entry => entry.Name == "pages").UserId;
        for (var i = 0; i < users.Length; i++)
            Assert.Equal(actAs == "PortalUser" ? users[i] : app, reads[i].ActingUser);

        // An age of zero forces a fresh query under the same identity.
        var fresh = await world.Access.DecideScopesAsync(world.Call(null, people[0], kind: CallKind.Stream),
            [(scope, new ScopeKey($"{row:D}"))], TimeSpan.Zero, null, AccessWorld.Token);
        Assert.Equal(ScopeAnswer.Allowed, Assert.Single(fresh));
        var again = world.Dataverse.Requests.For("smp_case");
        Assert.Equal(3, again.Count);
        Assert.Equal(actAs == "PortalUser" ? users[0] : app, again[^1].ActingUser);
    }

    [Fact]
    public async Task Advice_to_the_evaluator_does_not_make_the_baseline_mandatory()
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Scope("cases").OnRecord("smp_case").Allow(Rule.Advised<Evaluator>(Rule.Baseline())),
            time: _clock, portals: [new PortalPlan("customers", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser")],
            services: s => s.AddSingleton(_evaluator));
        var agent = world.Site.Role("Agent");
        var person = world.Contact(null, null, agent);
        world.Site.MapUser(person);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var scope = world.Get<Registrations>().Scopes["cases"];
        var answer = await world.Access.DecideScopesAsync(world.Call(null, person, kind: CallKind.Stream),
            [(scope, new ScopeKey($"{row:D}"))], Minute, null, AccessWorld.Token);
        Assert.Equal(ScopeAnswer.Allowed, Assert.Single(answer));
        Assert.All(world.Dataverse.Requests.For("smp_case"), request => Assert.False(request.Headers.ContainsKey("MSCRMCallerID")));
    }

    [Fact]
    public async Task MayCreate_inside_an_evaluator_respects_the_scope_age_for_generated_privileges()
    {
        await using var world = await AccessWorld.StartAsync(
            p => p.Scope("tasks").OnRecord("smp_case").Allow(Rule.Custom<Evaluator>()).MaxDecisionAge(TimeSpan.Zero),
            time: _clock, portals: [new PortalPlan("customers", DataModel.Enhanced, "Enhanced")], services: s => s.AddSingleton(_evaluator));
        var agent = world.Site.Role("Agent");
        world.Site.Permission("tasks", "smp_task", Scope.Global, Rights.All, [agent]);
        var person = world.Contact(null, null, agent);
        world.Site.MapUser(person);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var scope = world.Get<Registrations>().Scopes["tasks"];
        _evaluator.Answer = async (question, token) =>
            await question.MayCreateAsync("smp_task", new { smp_done = false }, token) ? AccessAnswer.Allow() : AccessAnswer.Deny("no tasks");
        var topic = Question.AboutScope(scope, new ScopeKey($"{row:D}"));
        async Task<ScopeAnswer> OpenAsync() => (await world.Get<TopicQuestions>().AskAsync(
            world.Call(null, person, kind: CallKind.Stream), [topic], Minute, AccessWorld.Token))[topic].Answer;

        Assert.Equal(ScopeAnswer.Allowed, await OpenAsync());
        world.Site.SetPrivilege(agent, Rights.Create, "smp_task", null);
        Assert.Equal(ScopeAnswer.Refused, await OpenAsync());
    }

    [Fact]
    public async Task A_late_answer_cannot_restore_an_expired_scope()
    {
        var streams = _world.Get<LiveStreams>();
        var questions = _world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = _world.Call(null, _ada, kind: CallKind.Stream);
        var scope = _world.Get<Registrations>().Scopes["pace10"];
        Question[] topics = [Question.AboutContact, Question.AboutScope(scope, new ScopeKey($"{_row:D}"))];
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        streams.Begin(stream, await questions.AskAsync(call, topics, Minute, AccessWorld.Token), null, []);
        _clock.Advance(TimeSpan.FromSeconds(10));
        var receiver = Assert.Single(streams.Tick());
        var askedAt = _clock.GetTimestamp();
        var answers = await questions.RecheckAsync(call, streams, receiver, Minute, AccessWorld.Token);
        _clock.Advance(TimeSpan.FromSeconds(13));
        streams.Tick();
        streams.Apply(receiver, answers, askedAt);
        Assert.NotNull(stream.Topics.Single(topic => topic.Question.Scope == scope).HeldFrom);
        Assert.Single(streams.Tick());
        streams.Remove(stream);
    }

    [Fact]
    public async Task Each_scope_is_checked_at_its_own_interval_while_the_contact_is_still_checked()
    {
        var streams = _world.Get<LiveStreams>();
        var questions = _world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = _world.Call(null, _ada, kind: CallKind.Stream);
        var key = new ScopeKey($"{_row:D}");
        var scopes = _world.Get<Registrations>().Scopes;
        Question[] topics = [Question.AboutContact, Question.AboutScope(scopes["pace10"], key), Question.AboutScope(scopes["pace60"], key)];
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        streams.Begin(stream, await questions.AskAsync(call, topics, Minute, AccessWorld.Token), null, []);
        for (var second = 1; second <= 120; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            foreach (var receiver in streams.Tick())
            {
                var now = _clock.GetTimestamp();
                var answers = await questions.RecheckAsync(call, streams, receiver, Minute, AccessWorld.Token);
                Assert.Contains(Question.AboutContact, answers.Keys);
                streams.Apply(receiver, answers, now);
            }
            Assert.False(stream.HasEnded);
            Assert.Equal(2 + second / 10 + second / 60, Reads);
        }

        streams.Remove(stream);
    }

    [Fact]
    public async Task Two_contacts_sharing_a_record_need_one_question_each_per_minute_across_tabs_calls_and_scopes()
    {
        for (var minute = 1; minute <= 5; minute++)
        {
            foreach (var contact in new[] { _ada, _ben })
            {
                var tasks = Enumerable.Range(0, 10).Select(i => i % 2 == 0 ? ScopeAsync(contact)
                    : _world.IsAllowedAsync("snapshot", contact, new CaseInput(_row)));
                Assert.All(await Task.WhenAll(tasks), allowed => Assert.True(allowed));
            }
            _clock.Advance(TimeSpan.FromSeconds(50));
            foreach (var contact in new[] { _ada, _ben })
            {
                var scope = _world.Get<Registrations>().Scopes["case"];
                var topic = Question.AboutScope(scope, new ScopeKey($"{_row:D}"));
                var checkedAgain = await _world.Get<TopicQuestions>().AskAsync(_world.Call(null, contact, kind: CallKind.Stream), [topic], Minute, AccessWorld.Token);
                Assert.Equal(ScopeAnswer.Allowed, checkedAgain[topic].Answer);
                var (_, result) = await _world.DecideAsync("chat", contact, new CaseInput(_row));
                Assert.True(result.IsAllowed);
                Assert.False(string.IsNullOrEmpty(result.Row!.ETag));
            }

            Assert.Equal(2 * minute, Reads);
            Assert.Equal(24 * minute, _evaluator.Asked.Count);
            _clock.Advance(TimeSpan.FromSeconds(11));
        }
    }

    [Fact]
    public async Task The_evaluator_runs_again_and_denials_are_not_remembered()
    {
        Assert.True(await ScopeAsync(_ada));
        _evaluator.Gives(AccessAnswer.Deny("no longer allowed"));
        Assert.False(await _world.IsAllowedAsync("snapshot", _ada, new CaseInput(_row)));
        Assert.False(await ScopeAsync(_ada));
        _evaluator.Gives(AccessAnswer.Allow());
        Assert.True(await ScopeAsync(_ada));
        Assert.Equal(1, Reads);
        _world.Dataverse.Update("smp_case", _row, new { statecode = 1 });
        Assert.False(await ScopeAsync(_ben));
        Assert.False(await ScopeAsync(_ben));
        _world.Dataverse.Update("smp_case", _row, new { statecode = 0 });
        Assert.True(await ScopeAsync(_ben));
        Assert.Equal(4, Reads);
    }

    [Fact]
    public async Task A_stricter_age_a_zero_age_job_and_declared_columns_never_use_an_old_answer()
    {
        Assert.True(await ScopeAsync(_ada));
        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await ScopeAsync(_ada, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, Reads);
        var input = new CaseInput(_row);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(await _world.IsAllowedAsync("fresh", _ada, input));
            _world.Dataverse.Update("smp_case", _row, new { smp_title = $"title{i}" });
            var (_, result) = await _world.DecideAsync("title", _ada, input);
            Assert.Equal($"title{i}", result.Row!.Values.Values["smp_title"]);
        }
        Assert.Equal(6, Reads);
    }

    [Theory]
    [InlineData("row")]
    [InlineData("site")]
    [InlineData("contact")]
    [InlineData("reconnect")]
    public async Task A_change_on_another_instance_invalidates_a_warm_decision(string change)
    {
        await using var other = await InstanceAsync(_world);
        using var subscription = _world.Get<AccessFacts>().Listen();
        var access = other.Get<IAccessCacheFactory>().Create(other.Call());
        Assert.True(await ScopeAsync(_ada));
        Assert.True(await _world.IsAllowedAsync("chat", _ada, new CaseInput(_row)));
        Assert.Equal(1, Reads);
        _world.Dataverse.Update("smp_case", _row, new { statecode = 1 });
        if (change == "contact") await access.ClearContactAsync(_ada, AccessWorld.Token);
        if (change == "site") await access.ClearSiteAsync("customers", AccessWorld.Token);
        if (change == "row") other.Access.AccessChanged(other.Environment(), "smp_case", _row, ["statecode"]);
        if (change == "reconnect") _world.Bell.Reconnect();
        Assert.False(await ScopeAsync(_ada));
        Assert.Equal(2, Reads);
    }
}
