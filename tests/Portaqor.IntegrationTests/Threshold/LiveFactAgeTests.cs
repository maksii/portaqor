using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

// The idle-page check measures allocations. Tracing listeners in other tests add work to every check.
[Collection(nameof(Echo.OutageTests))]
public sealed class LiveFactAgeTests
{
    private static readonly string[] ScopeNames = ["slow", "strict"];
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(30);
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private Task<AccessWorld> StartAsync(bool defaults = false, bool enhanced = false) => AccessWorld.StartAsync(p =>
    {
        foreach (var name in ScopeNames)
            p.Scope(name).OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.Where("statecode = 0")))
                .MaxDecisionAge(name == "strict" ? TimeSpan.FromSeconds(5) : Long).RecheckEvery(TimeSpan.FromHours(1));
    }, portals: enhanced ? [new PortalPlan("customers", DataModel.Enhanced, "Enhanced")] : null, time: _clock, settings: new()
    {
        ["Portaqor:Decisions:MaxAge"] = "00:30:00",
        ["Portaqor:Live:MaxDecisionAge"] = defaults ? null : "00:30:00",
        ["Portaqor:Live:RecheckEvery"] = "00:00:03",
        ["Portaqor:Live:StreamDuration"] = "01:00:00",
    });

    private async Task<(LiveStream Stream, Guid Contact, Guid Row, Guid Role)> OpenAsync(AccessWorld world, bool strict = false, int tokenSeconds = 3600)
    {
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [role]);
        var contact = world.Contact(null, null, role);
        if (world.Environment().Sites[0].Model == Portaqor.Configuration.PermissionModel.Enhanced) world.Site.MapUser(contact);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var streams = world.Get<LiveStreams>();
        var questions = world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = world.Call(null, contact, kind: CallKind.Stream);
        var scopes = world.Get<Registrations>().Scopes;
        var key = new ScopeKey($"{row:D}");
        List<Question> topics = [Question.AboutContact, Question.AboutScope(scopes["slow"], key)];
        if (strict) topics.Add(Question.AboutScope(scopes["strict"], key));
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], _clock.GetUtcNow().AddSeconds(tokenSeconds));
        var answers = await questions.AskAsync(call, topics, TimeSpan.FromSeconds(5), AccessWorld.Token);
        Assert.All(answers.Values, answer => Assert.Equal(ScopeAnswer.Allowed, answer.Answer));
        streams.Begin(stream, answers, null, []);
        return (stream, contact, row, role);
    }

    private async Task TickAsync(AccessWorld world)
    {
        var streams = world.Get<LiveStreams>();
        _clock.Advance(TimeSpan.FromSeconds(3));
        foreach (var receiver in streams.Tick())
        {
            var call = world.Call(null, receiver.Originator.ContactId, kind: CallKind.Stream);
            var now = _clock.GetTimestamp();
            var answers = await world.Get<TopicQuestions>().RecheckAsync(call, streams, receiver, TimeSpan.FromSeconds(5), AccessWorld.Token);
            streams.Apply(receiver, answers, now);
        }
    }

    [Theory]
    [InlineData(true, false, 6)]
    [InlineData(false, true, 33)]
    [InlineData(false, false, 1803)]
    public async Task The_shortest_followed_scope_and_the_default_still_bound_contact_facts(bool strict, bool defaults, int seconds)
    {
        await using var world = await StartAsync(defaults);
        var (stream, contact, _, _) = await OpenAsync(world, strict);
        world.Dataverse.Update("contact", contact, new { statecode = 1 });
        for (var elapsed = 3; elapsed < seconds; elapsed += 3)
        {
            await TickAsync(world);
            Assert.False(stream.HasEnded);
        }

        await TickAsync(world);
        Assert.Same(Frame.EndOfPermission, stream.EndedBy);
        world.Get<LiveStreams>().Remove(stream);
    }

    [Theory]
    [InlineData("contact")]
    [InlineData("row")]
    [InlineData("site")]
    [InlineData("roleprivileges")]
    [InlineData("reconnect")]
    public async Task An_invalidation_on_another_instance_rechecks_even_an_hourly_scope(string change)
    {
        await using var world = await StartAsync(enhanced: change == "roleprivileges");
        await using var other = await AccessWorld.StartAsync(p => p.Scope("other").OnRecord("smp_case").Allow(Rule.Baseline()), like: world, time: _clock);
        using var subscription = world.Get<AccessFacts>().Listen();
        var (stream, contact, row, role) = await OpenAsync(world);
        await TickAsync(world);
        Assert.False(stream.HasEnded);
        var access = other.Get<IAccessCacheFactory>().Create(other.Call());
        if (change == "row")
        {
            world.Dataverse.Update("smp_case", row, new { statecode = 1 });
            other.Access.AccessChanged(other.Environment(), "smp_case", row, ["statecode"]);
        }
        else if (change == "roleprivileges")
        {
            world.Site.Lagging = true;
            world.Site.SetPrivilege(role, Rights.Read, "smp_case", null);
            other.Access.AccessChanged(other.Environment(), change, Guid.NewGuid(), null);
        }
        else
        {
            world.Site.Unassign(contact, role);
            if (change == "contact") await access.ClearContactAsync(contact, AccessWorld.Token);
            if (change == "site") await access.ClearSiteAsync("customers", AccessWorld.Token);
            if (change == "reconnect") world.Bell.Reconnect();
        }
        await TickAsync(world);
        Assert.Same(Frame.EndOfPermission, stream.EndedBy);
        world.Get<LiveStreams>().Remove(stream);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_invalidation_between_the_decision_and_its_application_holds_the_scope(bool retained)
    {
        await using var world = await StartAsync();
        var (stream, contact, row, _) = await OpenAsync(world);
        var streams = world.Get<LiveStreams>();
        var questions = world.Get<TopicQuestions>();
        _clock.Advance(TimeSpan.FromSeconds(3));
        var receiver = Assert.Single(streams.Tick());
        var call = world.Call(null, contact, kind: CallKind.Stream);
        var now = _clock.GetTimestamp();
        var answers = retained
            ? await questions.RecheckAsync(call, streams, receiver, Long, AccessWorld.Token)
            : await questions.AskAsync(call, streams.QuestionsOf(receiver), Long, AccessWorld.Token);
        world.Dataverse.Update("smp_case", row, new { statecode = 1 });
        world.Access.AccessChanged(world.Environment(), "smp_case", row, ["statecode"]);
        streams.Apply(receiver, answers, now);
        Assert.NotNull(stream.Topics.Single(topic => topic.Question.Scope is not null).HeldFrom);
        await TickAsync(world);
        Assert.Same(Frame.EndOfPermission, stream.EndedBy);
        streams.Remove(stream);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Parent_changes_apply_even_without_a_record_cache_entry(bool cache)
    {
        await using var world = await AccessWorld.StartAsync(p => p.Scope("task").OnRecord("smp_task").Allow(Rule.Baseline())
            .MaxDecisionAge(Long).MaxRecordAge(cache ? Long : TimeSpan.Zero).RecheckEvery(TimeSpan.FromHours(1)),
            time: _clock, settings: new() { ["Portaqor:Live:RecheckEvery"] = "00:00:03" });
        var role = world.Site.Role("Agent");
        var parent = world.Site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
        world.Site.Permission("tasks", "smp_task", Scope.Parent, Rights.Read, [], "smp_case_smp_task", parent);
        var contact = world.Contact(null, null, role);
        var row = world.Dataverse.Add("smp_case", new { smp_contactid = contact });
        var task = world.Dataverse.Add("smp_task", new { smp_caseid = row });
        var streams = world.Get<LiveStreams>();
        var questions = world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = world.Call(null, contact, kind: CallKind.Stream);
        var taskScope = world.Get<Registrations>().Scopes["task"];
        Question[] topics = [Question.AboutContact, Question.AboutScope(taskScope, task)];
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        streams.Begin(stream, await questions.AskAsync(call, topics, Long, AccessWorld.Token), null, []);
        Assert.Equal(2, stream.Topics.Count);
        world.Dataverse.Update("smp_case", row, new { smp_contactid = world.Contact() });
        world.Access.AccessChanged(world.Environment(), "smp_case", row, ["smp_contactid"]);
        await TickAsync(world);
        Assert.Same(Frame.EndOfPermission, stream.EndedBy);
        streams.Remove(stream);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task Rechecking_idle_pages_keeps_the_grants_and_their_original_deadline(int count)
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Scope("idle").WithoutRecord("An open page").Allow(Rule.SignedIn()).RecheckEvery(TimeSpan.FromHours(1));
            p.Message<CaseInput>("update", "idle");
        }, time: _clock);
        var streams = world.Get<LiveStreams>();
        var questions = world.Get<TopicQuestions>();
        await streams.RestartAsync("0a1b2c3d", new EventPosition(1000, 0), AccessWorld.Token);
        var call = world.Call(null, world.Contact(), kind: CallKind.Stream);
        var scope = world.Get<Registrations>().Scopes["idle"];
        Question[] topics = [Question.AboutContact, .. Enumerable.Range(0, count).Select(i => Question.AboutScope(scope, $"form-{i}"))];
        var stream = streams.Open(new DefaultHttpContext(), call, [.. questions.TopicsOf(topics)], null);
        streams.Begin(stream, await questions.AskAsync(call, topics, Long, AccessWorld.Token), null, []);
        Assert.Equal(2 * count + 1, stream.Topics.Count);
        var deadline = stream.ScopeDeadline;
        _clock.Advance(TimeSpan.FromSeconds(10));
        var token = AccessWorld.Token;
        async Task CheckAsync()
        {
            var answers = await questions.RecheckAsync(call, streams, stream.Receiver, Long, token);
            streams.Apply(stream.Receiver, answers, _clock.GetTimestamp());
        }

        for (var i = 0; i < 20; i++) await CheckAsync();
        const int Rounds = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < Rounds; i++) await CheckAsync();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        TestContext.Current.TestOutputHelper?.WriteLine($"{Rounds} rechecks, {count} scopes, {bytes / Rounds} bytes each, {elapsed.TotalMilliseconds} ms");
        Assert.Equal(deadline, stream.ScopeDeadline);
        Assert.False(stream.HasEnded);
        Assert.All(stream.Topics, topic => Assert.Null(topic.HeldFrom));
        Assert.Single(world.Dataverse.Requests.For("contact"));
        Assert.InRange(bytes / Rounds, 0, 8000 + count * 500);
        streams.Remove(stream);
    }

    [Fact]
    public async Task A_long_fact_age_never_extends_the_sign_in()
    {
        await using var world = await StartAsync();
        var (stream, _, _, _) = await OpenAsync(world, tokenSeconds: 6);
        await TickAsync(world);
        Assert.False(stream.HasEnded);
        await TickAsync(world);
        Assert.Same(Frame.EndOfTime, stream.EndedBy);
        world.Get<LiveStreams>().Remove(stream);
    }
}
