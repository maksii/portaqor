using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Rules about the row in question, about a row that the input names, and about a row that a handler creates later.</summary>
public sealed class RowConditionTests : IAsyncLifetime
{
    private const string Repairs = "smp_kind = 1";

    private readonly Evaluator _evaluator = new();
    private AccessWorld _world = null!;
    private FakeDataverse _d = null!;
    private Guid _role, _ada, _ben, _repair, _return, _foreign, _create;

    private static Rule Open => Rule.All(Rule.Baseline(), Rule.Where(Repairs));

    private static Rule BelowRepair => Rule.All(Rule.SignedIn(), Rule.WhereRow<CaseInput>("smp_case", input => input.CaseId, Repairs));

    private static Rule MayAddTask => Rule.All(Rule.SignedIn(), Rule.MayCreate("smp_task", "smp_caseid"));

    public async ValueTask InitializeAsync()
    {
        _world = await AccessWorld.StartAsync(
            p =>
            {
                p.Scope("open").OnRecord("smp_case").Allow(Open);
                p.Scope("tasks").OnRecord("smp_case").Allow(MayAddTask);
            },
            services: services => services.AddSingleton(_evaluator));
        _d = _world.Dataverse;
        _role = _world.Site.Role("Agent");
        _world.Site.Permission("own", "smp_case", Scope.Contact, Rights.Read | Rights.Write | Rights.Append | Rights.AppendTo, [_role], "smp_contact_smp_case");
        _ada = _world.Contact(null, null, _role);
        _ben = _world.Contact(null, null, _role);
        _repair = _d.Add("smp_case", new { smp_title = "repair", smp_kind = 1, smp_priority = 3, smp_contactid = _ada });
        _return = _d.Add("smp_case", new { smp_title = "return", smp_kind = 2, smp_contactid = _ada });
        _foreign = _d.Add("smp_case", new { smp_title = "foreign", smp_kind = 1, smp_contactid = _ben });
    }

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    /// <summary>The tasks below an own case may be created, with everything that this needs.</summary>
    private void AllowTasks()
    {
        var own = _world.Site.Permission("own to add", "smp_case", Scope.Contact, Rights.Append, [_role], "smp_contact_smp_case");
        _create = _world.Site.Permission("tasks", "smp_task", Scope.Parent, Rights.Create | Rights.AppendTo, [_role], "smp_case_smp_task", own);
    }

    [Fact]
    public async Task A_condition_decides_about_the_row_and_about_a_list_in_the_same_request()
    {
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _repair, Open));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _return, Open));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _foreign, Open));
        Assert.Equal([_repair], (await _world.ListAsync(_ada, Open))!);
        Assert.Equal([_repair, _foreign], (await _world.ListAsync(_ada, Rule.All(Rule.SignedIn(), Rule.Where(Repairs))))!);
        Assert.Equal([_repair], (await _world.ListAsync(_ada, Rule.All(Rule.Baseline(), Rule.Where(Repairs, "smp_priority > 2"))))!);
        Assert.Empty((await _world.ListAsync(_ada, Rule.All(Rule.Baseline(), Rule.Where(Repairs, "smp_priority > 3"))))!);

        // The metadata, roles and permissions are known now. The condition costs nothing beside the row itself.
        var plain = await _world.Dataverse.Requests.CountDuringAsync(() => _world.MayAsync(Privilege.Read, _ada, _repair));
        Assert.Equal(plain, await _world.Dataverse.Requests.CountDuringAsync(() => _world.MayAsync(Privilege.Read, _ada, _repair, Open)));
        Assert.Equal(1, plain);
    }

    [Fact]
    public async Task A_write_may_end_what_the_condition_asks_for()
    {
        var close = Ask.Rules(Open, Privilege.Write, writes: ["smp_kind", "smp_title"], changesAccess: []);
        Assert.Null(await _world.UpdateAsync(close, _ada, _repair, new { smp_kind = 2, smp_title = "done" }));
        Assert.Equal("done", _d.Find("smp_case", _repair)!["smp_title"]);
        // From now on it is closed.
        Assert.Equal(ErrorCode.Denied, (await _world.UpdateAsync(close, _ada, _repair, new { smp_title = "again" }))!.Code);
        // And a write cannot open a row for itself.
        Assert.Equal(ErrorCode.Denied, (await _world.UpdateAsync(close, _ada, _return, new { smp_kind = 1 }))!.Code);
        Assert.Equal(2, _d.Find("smp_case", _return)!.Values["smp_kind"]);
    }

    /// <summary>What the permissions say about the row after the write still counts.</summary>
    [Fact]
    public async Task A_condition_does_not_excuse_a_write_that_gives_the_row_away()
    {
        var give = Ask.Rules(Open, Privilege.Write, writes: ["smp_kind"], lookups: [Ask.Link("smp_contactid", "contact", Rule.SignedIn())], changesAccess: ["smp_contactid"]);
        Assert.Equal(ErrorCode.Denied, (await _world.UpdateAsync(give, _ada, _repair, new { smp_kind = 2, smp_contactid = _ben }))!.Code);
        Assert.Equal(1, _d.Find("smp_case", _repair)!.Values["smp_kind"]);
    }

    [Fact]
    public async Task A_row_that_closes_between_the_check_and_the_write_is_not_changed()
    {
        var rules = Ask.Rules(Open, Privilege.Write, writes: ["smp_title"]);
        var call = _world.Call(null, _ada);
        Assert.True((await _world.DecideAsync(rules, call, _repair)).IsAllowed);
        _d.Update("smp_case", _repair, new { smp_kind = 2 });
        var refusal = await Assert.ThrowsAsync<PortaqorException>(async () => await _world.Get<Portaqor.Tether.IDataverseConnection>().UpdateAsync(
            call, await _world.Access.CheckUpdateAsync(call, rules, call.Row!, RowValues.From(new { smp_title = "late" }), AccessWorld.Token), AccessWorld.Token));
        Assert.Contains(refusal.Code, new[] { ErrorCode.Denied, ErrorCode.Conflict });
        Assert.Equal("repair", _d.Find("smp_case", _repair)!["smp_title"]);
    }

    [Fact]
    public async Task A_scope_with_a_condition_ends_when_the_row_closes()
    {
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Refused], await ScopesAsync("open", _repair, _return, _foreign));
        _d.Update("smp_case", _repair, new { smp_kind = 2 });
        Assert.Equal([ScopeAnswer.Refused], await ScopesAsync("open", _repair));
    }

    [Fact]
    public async Task A_row_of_the_input_is_asked_for_once_and_an_outage_is_no_refusal()
    {
        var create = Ask.Rules(BelowRepair, Privilege.Create, "smp_task", TargetKind.Create, writes: ["smp_name"]);
        async Task<Decision> AskAsync(Guid id) => await _world.DecideAsync(create, _ada, input: new CaseInput(id));
        Assert.True((await AskAsync(_repair)).IsAllowed);
        Assert.Contains("does not fit", (await AskAsync(_return)).Reason, StringComparison.Ordinal);
        Assert.False((await AskAsync(Guid.CreateVersion7())).IsAllowed);
        Assert.Contains("names no row", (await AskAsync(Guid.Empty)).Reason, StringComparison.Ordinal);
        Assert.False((await _world.DecideAsync(create, (Guid?)null, input: new CaseInput(_repair))).IsAllowed);

        Assert.Equal(1, await _d.Requests.CountDuringAsync(() => AskAsync(_repair)));
        var twice = Ask.Rules(Rule.Any(BelowRepair, BelowRepair), Privilege.Read);
        await _world.DecideAsync(twice, _ada, _return, input: new CaseInput(_return));

        _d.Faults.On("smp_case", Fault.Unavailable());
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => AskAsync(_repair))).Code);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.MayAsync(Privilege.Read, _ada, _repair, Open))).Code);
        _d.Faults.Clear();
        Assert.True((await AskAsync(_repair)).IsAllowed);
    }

    [Fact]
    public async Task Two_conditions_with_the_same_description_cannot_substitute_for_each_other()
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Scope("details").OnRecord("smp_case").Allow(Rule.All(Rule.SignedIn(), Rule.Where("smp_title = 'repair'", "statecode = 0")));
            p.Operation<CaseInput, None>("preview").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .Allow(Rule.All(Rule.SignedIn(), Rule.Where("smp_title = 'repair and statecode = 0'"))).ReadOnly()
                .Handle((_, _, _) => Task.FromResult(None.Value));
        });
        var id = world.Dataverse.Add("smp_case", new { smp_title = "repair and statecode = 0" });
        var (call, result) = await world.DecideAsync("preview", world.Contact(), new CaseInput(id));
        Assert.True(result.IsAllowed);
        var scopes = new CallScopes(call, world.Get<Registrations>(), world.Access, TimeSpan.FromMinutes(1));
        var error = await Assert.ThrowsAsync<PortaqorException>(() => scopes.AllowAsync(scopes.Find("details"), new ScopeKey($"{id:D}"), AccessWorld.Token));
        Assert.Equal(ErrorCode.Denied, error.Code);
    }

    [Fact]
    public async Task A_new_row_below_the_record_is_asked_by_the_permissions()
    {
        Assert.Equal([ScopeAnswer.Refused], await ScopesAsync("tasks", _repair));
        AllowTasks();
        await _world.RefreshAsync();
        // Each case has an answer of its own, also when many are asked together.
        Assert.Equal([ScopeAnswer.Allowed, ScopeAnswer.Refused, ScopeAnswer.Allowed], await ScopesAsync("tasks", _repair, _foreign, _return));
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _repair, MayAddTask));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _foreign, MayAddTask));
        Assert.False((await _world.DecideAsync(Ask.Rules(MayAddTask, Privilege.Read), (Guid?)null, _repair)).IsAllowed);

        _world.Site.SetActive(_create, false);
        await _world.RefreshAsync();
        Assert.Equal([ScopeAnswer.Refused], await ScopesAsync("tasks", _repair));
    }

    [Fact]
    public async Task A_rule_of_the_consumer_asks_the_same_question()
    {
        AllowTasks();
        await _world.RefreshAsync();
        var custom = Rule.Custom<Evaluator>();
        _evaluator.Answer = async (question, token) =>
            await question.MayCreateAsync("smp_task", new { smp_name = "x", smp_caseid = question.RecordId }, token) ? AccessAnswer.Allow() : AccessAnswer.Deny("no task here");
        Assert.True(await _world.MayAsync(Privilege.Read, _ada, _repair, custom));
        Assert.False(await _world.MayAsync(Privilege.Read, _ada, _foreign, custom));
        // Without the parent no permission gives it.
        Assert.False(await _world.Access.MayCreateAsync(_world.Call(null, _ada), "smp_task", new Dictionary<string, object?>(), AccessWorld.Token));

        var input = Rule.MayCreate<CaseInput>("smp_task", values => new { smp_caseid = values.CaseId });
        var none = Ask.Rules(input, Privilege.None, target: TargetKind.None);
        Assert.True((await _world.DecideAsync(none, _ada, input: new CaseInput(_repair))).IsAllowed);
        Assert.False((await _world.DecideAsync(none, _ada, input: new CaseInput(_foreign))).IsAllowed);
        Assert.False((await _world.DecideAsync(none, _ada, input: new CaseInput(Guid.Empty))).IsAllowed);

        _world.Get<AccessFacts>().ClearAll();
        _d.Faults.Add(Fault.Unavailable(), _ => true);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => _world.DecideAsync(none, _ada, input: new CaseInput(_repair)))).Code);
        _d.Faults.Clear();
    }

    [Fact]
    public async Task Mistakes_in_conditions_and_new_rows_stop_the_start()
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Scope("column").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.Where("smp_missing = 1")));
            p.Scope("value").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.Where("smp_kind = 'red'")));
            p.Scope("table").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.MayCreate("smp_nothing")));
            p.Scope("lookup").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.MayCreate("smp_task", "smp_contactid")));
            p.Operation<CaseInput, None>("other").OnCreate("smp_task").Allow(Rule.All(Rule.Baseline(), Rule.WhereRow<CaseInput>("smp_case", input => input.CaseId, "smp_gone = 1")))
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Scope("fine").OnRecord("smp_case").Allow(Rule.All(Rule.Baseline(), Rule.Where(Repairs), Rule.MayCreate("smp_task", "smp_caseid")));
        });
        var errors = (await world.CheckAsync()).Errors;
        foreach (var (name, text) in new[] { ("column", "smp_missing"), ("value", "smp_kind"), ("table", "smp_nothing"), ("lookup", "is no lookup to 'smp_case'"), ("other", "smp_gone") })
            Assert.Contains(errors, error => error.Contains(name, StringComparison.Ordinal) && error.Contains(text, StringComparison.Ordinal));
        Assert.DoesNotContain(errors, error => error.Contains("scope fine", StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<ScopeAnswer>> ScopesAsync(string name, params Guid[] ids)
    {
        var scope = _world.Get<Registrations>().Scopes[name];
        return await _world.Access.DecideScopesAsync(
            _world.Call(null, _ada, kind: CallKind.Stream), [.. ids.Select(id => (scope, new ScopeKey(id.ToString("D"))))], TimeSpan.Zero, null, AccessWorld.Token);
    }
}
