using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Tether;
using Portaqor.Threshold;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Many contacts following the same records, and a burst of writes while the pages are open.</summary>
public sealed class GrantCostTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Warm_grants_are_shared_and_writes_only_clear_the_affected_rows()
    {
        static Rule Open() => Rule.All(Rule.SignedIn(), Rule.Where("statecode = 0", "smp_kind = 1"));
        await using var world = await AccessWorld.StartAsync(p =>
        {
            p.Scope("open").OnRecord("smp_case").Allow(Open());
            p.Operation<CaseInput, None>("snapshot").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                .ReadOnly().Allow(Open()).Handle((_, _, _) => Task.FromResult(None.Value));
        }, time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var people = Enumerable.Range(0, 32).Select(_ => world.Contact(null, null)).ToArray();
        var rows = Enumerable.Range(0, 200).Select(_ => world.Dataverse.Add("smp_case", new { smp_kind = 1 })).ToArray();
        var scope = world.Get<Registrations>().Scopes["open"];
        var topics = rows.Select(id => (scope, new ScopeKey($"{id:D}"))).ToArray();
        var calls = people.Select(person => world.Call(null, person, kind: CallKind.Stream)).ToArray();
        var grants = world.Get<AccessFacts>().Records;
        var env = world.Environment();
        int Reads() => world.Dataverse.Requests.For("smp_case").Count;
        async Task FollowAsync(int person)
        {
            var answers = await world.Access.DecideScopesAsync(calls[person], topics, TimeSpan.FromMinutes(1), null, AccessWorld.Token);
            Assert.Equal(rows.Length, answers.Count);
            Assert.True(answers.All(answer => answer == ScopeAnswer.Allowed));
        }

        for (var i = 0; i < people.Length; i++) await FollowAsync(i);
        Assert.Equal(people.Length, Reads());
        var input = new CaseInput(rows[0]);
        Assert.True(await world.IsAllowedAsync("snapshot", people[0], input));
        await FollowAsync(0);
        var started = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 80; i++) await FollowAsync(i % people.Length);
        Report("16,000 warm scope checks", started, bytes);
        started = Stopwatch.GetTimestamp();
        bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) Assert.True(await world.IsAllowedAsync("snapshot", people[i % people.Length], input));
        Report("1,000 warm operation checks", started, bytes);
        Assert.Equal(people.Length, Reads());

        var others = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToArray();
        started = Stopwatch.GetTimestamp();
        bytes = GC.GetAllocatedBytesForCurrentThread();
        foreach (var other in others) grants.Clear(env, "smp_case", other);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        Report("1,000 unrelated row changes", started, bytes);
        // Well under a kilobyte per change even with 6,400 grants. No walk of the filter trees.
        Assert.InRange(allocated, 0, 1_000_000);
        await FollowAsync(0);
        Assert.Equal(people.Length, Reads());
        started = Stopwatch.GetTimestamp();
        bytes = GC.GetAllocatedBytesForCurrentThread();
        foreach (var row in rows.Skip(1)) grants.Clear(env, "smp_case", row);
        Report("199 changes with 32 contacts each", started, bytes);
        for (var i = 0; i < people.Length; i++) Assert.True(await world.IsAllowedAsync("snapshot", people[i], input));
        Assert.Equal(people.Length, Reads());
        for (var i = 0; i < people.Length; i++) await FollowAsync(i);
        Assert.Equal(people.Length * 2, Reads());
        grants.Clear(new ContactKey(calls[0].Site, people[0]));
        await FollowAsync(1);
        Assert.Equal(people.Length * 2, Reads());
        await FollowAsync(0);
        Assert.Equal(people.Length * 2 + 1, Reads());
        grants.Clear(env, "smp_case", null);
        await FollowAsync(1);
        Assert.Equal(people.Length * 2 + 2, Reads());
    }

    [Fact]
    public async Task A_joined_table_change_clears_the_dependent_filter_only()
    {
        await using var world = await AccessWorld.StartAsync();
        var token = AccessWorld.Token;
        var contact = world.Contact();
        var caller = await world.Get<CallerReader>().ReadAsync(world.Call(null, contact).ForCheck(), TimeSpan.FromMinutes(1), token);
        var account = world.Dataverse.Add("account", new { name = "North" });
        var row = world.Dataverse.Add("smp_case", new { smp_accountid = account });
        var grants = world.Get<AccessFacts>().Records;
        var env = world.Environment();
        var data = Ask.Rules(Rule.SignedIn(), Privilege.Read);
        var table = (await world.Get<ITableCatalog>().FindAsync(env, "smp_case", token))!;
        var joined = RowPredicate.AllOf(RowPredicate.Equal("statecode", 0), RowPredicate.AnyOf(
            RowPredicate.Equal("smp_kind", 2), RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Equal("name", "North"))));
        Task<IEnumerable<Guid>> AskAsync(RowPredicate where) => grants.VisibleAsync(caller, data, table, where, null, [row], token);

        Assert.Single(await AskAsync(joined));
        Assert.Single(await AskAsync(RowPredicate.Everything));
        world.Dataverse.Update("account", account, new { name = "West" });
        grants.Clear(env, "account", account);
        Assert.Empty(await AskAsync(joined));
        Assert.Single(await AskAsync(RowPredicate.Everything));
        Assert.Equal(3, world.Dataverse.Requests.For("smp_case").Count);
    }

    [Fact]
    public async Task Repeated_changes_in_one_joined_table_do_not_keep_revisiting_invalid_grants()
    {
        await using var world = await AccessWorld.StartAsync(time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        var token = AccessWorld.Token;
        var grants = world.Get<AccessFacts>().Records;
        var env = world.Environment();
        var data = Ask.Rules(Rule.SignedIn(), Privilege.Read);
        var table = (await world.Get<ITableCatalog>().FindAsync(env, "smp_case", token))!;
        var account = world.Dataverse.Add("account", new { name = "North" });
        var ids = Enumerable.Range(0, 200).Select(_ => world.Dataverse.Add("smp_case", new { smp_accountid = account })).ToArray();
        var joined = RowPredicate.Related("account", "accountid", "smp_accountid", RowPredicate.Equal("name", "North"));
        var people = new List<Caller>();
        for (var i = 0; i < 32; i++)
        {
            var call = world.Call(null, world.Contact()).ForCheck();
            var caller = await world.Get<CallerReader>().ReadAsync(call, TimeSpan.FromMinutes(1), token);
            people.Add(caller);
            Assert.Equal(200, (await grants.VisibleAsync(caller, data, table, joined, null, ids, token)).Count());
        }
        Assert.Equal(32, world.Dataverse.Requests.For("smp_case").Count);
        world.Dataverse.Update("account", account, new { name = "West" });
        var started = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) grants.Clear(env, "account", account);
        Report("1,000 joined table changes after 6,400 grants", started, bytes);
        foreach (var caller in people) Assert.Empty(await grants.VisibleAsync(caller, data, table, joined, null, ids, token));
        Assert.Equal(64, world.Dataverse.Requests.For("smp_case").Count);
    }

    private void Report(string workload, long started, long bytes) =>
        output.WriteLine($"{workload} took {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.00} ms and {GC.GetAllocatedBytesForCurrentThread() - bytes} bytes.");
}
