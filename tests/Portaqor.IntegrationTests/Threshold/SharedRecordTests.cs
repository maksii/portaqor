using Microsoft.Extensions.Time.Testing;
using Portaqor.Definitions;
using Portaqor.Threshold;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Threshold;

/// <summary>Effects in Portaqor can need Write on a record without changing it in Dataverse.</summary>
public sealed class SharedRecordTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static void Register(PortaqorBuilder p)
    {
        foreach (var name in new[] { "typing", "view", "ordinary", "fresh" })
        {
            var required = name == "view" ? Privilege.Read : Privilege.Read | Privilege.Write;
            var operation = p.Operation<CaseInput, None>(name).OnRecord("smp_case", input => input.CaseId, required)
                .Allow(Rule.All(Rule.Baseline(), Rule.Where("statecode = 0"))).MaxDecisionAge(Minute);
            if (name != "ordinary") operation.SharesRecordCheck();
            if (name == "fresh") operation.MaxRecordAge(TimeSpan.Zero);
            operation.Handle((_, _, _) => Task.FromResult(None.Value));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("PortalUser")]
    [InlineData("Application")]
    public async Task Ten_calls_share_only_the_same_contact_record_actor_and_privileges(string? actAs)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var portal = actAs is null ? new PortalPlan("customers") : new PortalPlan("customers", DataModel.Enhanced, "Enhanced", ActAs: actAs);
        await using var world = await AccessWorld.StartAsync(Register, time: clock, portals: [portal]);
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read | Rights.Write, [role]);
        var contacts = Enumerable.Range(0, 2).Select(_ => world.Contact(null, null, role)).ToArray();
        if (actAs is not null)
            foreach (var person in contacts) world.Site.MapUser(person);
        var rows = Enumerable.Range(0, 2).Select(_ => world.Dataverse.Add("smp_case", new { smp_title = "old" })).ToArray();
        int Reads() => world.Dataverse.Requests.For("smp_case").Count;
        int Checks() => world.Dataverse.Requests.Operations.Count(request => request.Address.Contains("RetrievePrincipalAccess", StringComparison.Ordinal));
        var input = new CaseInput(rows[0]);
        Assert.True(await world.IsAllowedAsync("view", contacts[0], input));
        foreach (var contact in contacts)
        {
            foreach (var row in rows)
            {
                var ten = Enumerable.Range(0, 10).Select(_ => world.IsAllowedAsync("typing", contact, new CaseInput(row)));
                Assert.All(await Task.WhenAll(ten), allowed => Assert.True(allowed));
            }
        }

        Assert.Equal(5, Reads());
        Assert.Equal(actAs == "PortalUser" ? 4 : 0, Checks());
        for (var i = 0; i < 10; i++) Assert.True(await world.IsAllowedAsync("typing", contacts[0], input));
        Assert.Equal(5, Reads());
        Assert.Equal(actAs == "PortalUser" ? 4 : 0, Checks());
        for (var i = 0; i < 2; i++)
        {
            Assert.True(await world.IsAllowedAsync("ordinary", contacts[0], input));
            Assert.True(await world.IsAllowedAsync("fresh", contacts[0], input));
        }

        Assert.Equal(9, Reads());
        clock.Advance(Minute + TimeSpan.FromSeconds(1));
        Assert.True(await world.IsAllowedAsync("typing", contacts[0], input));
        Assert.Equal(10, Reads());
        world.Dataverse.Update("smp_case", rows[0], new { statecode = 1 });
        world.Access.AccessChanged(world.Environment(), "smp_case", rows[0], ["statecode"]);
        Assert.False(await world.IsAllowedAsync("typing", contacts[0], input));
        Assert.False(await world.IsAllowedAsync("typing", contacts[0], input));
        // Each refusal also explains which part of the All rule refused the row.
        Assert.Equal(14, Reads());
    }

    [Fact]
    public async Task Mapped_write_rights_must_hold_and_a_change_during_the_rights_check_discards_the_read()
    {
        await using var world = await AccessWorld.StartAsync(Register, portals: [new PortalPlan("customers", DataModel.Enhanced, "Enhanced", ActAs: "PortalUser")]);
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.All, [role]);
        var person = world.Contact(null, null, role);
        var mapped = world.Site.MapUser(person);
        var id = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var input = new CaseInput(id);
        static bool RightsQuery(DataverseRequest request) => request.Address.Contains("RetrievePrincipalAccess", StringComparison.Ordinal);

        world.Dataverse.Faults.Add(Fault.ChangedBody(_ => """{"AccessRights":"ReadAccess"}"""), RightsQuery, 1);
        Assert.False(await world.IsAllowedAsync("typing", person, input));
        Assert.Equal(mapped, Assert.Single(world.Dataverse.Requests.Operations, RightsQuery).ActingUser);

        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Dataverse.Faults.Add(Fault.Until(release.Task), request => RightsQuery(request) && checking.TrySetResult(), 1);
        var pending = world.IsAllowedAsync("typing", person, input);
        try
        {
            await checking.Task.WaitAsync(TimeSpan.FromSeconds(10), AccessWorld.Token);
            world.Dataverse.Update("smp_case", id, new { statecode = 1 });
            world.Access.AccessChanged(world.Environment(), "smp_case", id, ["statecode"]);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.False(await pending);
        Assert.Equal(2, world.Dataverse.Requests.Operations.Count(RightsQuery));
    }

    [Fact]
    public async Task Sharing_in_the_outer_operation_never_lets_a_writing_job_reuse_its_grant()
    {
        await using var world = await AccessWorld.StartAsync(p =>
        {
            Register(p);
            p.Job<CaseInput, None>("update").OnRecord("smp_case", input => input.CaseId, Privilege.Read | Privilege.Write)
                .Allow(Rule.All(Rule.Baseline(), Rule.Where("statecode = 0"))).Writes("smp_title").Handle((_, _, _) => Task.FromResult(None.Value));
        });
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.All, [role]);
        var person = world.Contact(null, null, role);
        var input = new CaseInput(world.Dataverse.Add("smp_case", new { smp_title = "old" }));
        var (call, decision) = await world.DecideAsync("typing", person, input);
        Assert.True(decision.IsAllowed);
        world.Dataverse.Update("smp_case", input.CaseId, new { statecode = 1 });
        var job = world.Get<Registrations>().Jobs["update"];
        Assert.False((await world.Access.DecideAsync(AccessRequest.ForStart(call, job, input), AccessWorld.Token)).IsAllowed);
    }

    [Fact]
    public async Task A_cached_read_does_not_grant_write()
    {
        await using var world = await AccessWorld.StartAsync(Register);
        var role = world.Site.Role("Reader");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [role]);
        var person = world.Contact(null, null, role);
        var input = new CaseInput(world.Dataverse.Add("smp_case", new { smp_title = "case" }));
        Assert.True(await world.IsAllowedAsync("view", person, input));
        Assert.False(await world.IsAllowedAsync("typing", person, input));
    }

    [Fact]
    public async Task The_checked_record_and_the_application_reject_every_write_before_contacting_Dataverse()
    {
        await using var world = await AccessWorld.StartAsync(Register);
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.All, [role]);
        var person = world.Contact(null, null, role);
        var id = world.Dataverse.Add("smp_case", new { smp_title = "old" });
        var (call, decision) = await world.DecideAsync("typing", person, new CaseInput(id));
        Assert.True(decision.IsAllowed);
        var record = call.Record;
        var app = call.AsApplication("Test the limits of this call.");
        var token = AccessWorld.Token;
        Assert.Equal(id, record.Id);
        Assert.Equal("smp_case", record.Table);
        Assert.Contains("SharesRecordCheck", Assert.Throws<InvalidOperationException>(() => record.Version).Message, StringComparison.Ordinal);
        world.Dataverse.Update(record.Table, id, new { smp_title = "new" });
        var fresh = await app.ReadAsync(record.Table, id, ["smp_title"], token);
        Assert.Equal("new", fresh!.Get<string>("smp_title"));
        world.Dataverse.Requests.Clear();
        var values = new { smp_title = "blocked" };
        var row = new RowReference(record.Table, id);
        await BlockedAsync(() => record.ReadAsync<CaseInput>(token));
        await BlockedAsync(() => record.UpdateAsync(values, token));
        await BlockedAsync(() => record.DeleteAsync(token));
        await BlockedAsync(() => record.LinkAsync("link", id, token));
        await BlockedAsync(() => record.UnlinkAsync("link", id, token));
        await BlockedAsync(() => app.GetTokenAsync(token));
        await BlockedAsync(() => app.ExecuteAsync<CaseInput>("message", values, token));
        await BlockedAsync(() => app.CreateAsync(row.Table, values, token));
        await BlockedAsync(() => app.CreateAsync(row.Table, id, values, token));
        await BlockedAsync(() => app.CreateManyAsync(row.Table, [values], token));
        await BlockedAsync(() => app.CreateManyAsync(row.Table, [new RowCreate(id, values)], token));
        await BlockedAsync(() => app.UpdateAsync(row.Table, id, values, token));
        await BlockedAsync(() => app.UpdateManyAsync(row.Table, [new RowUpdate(id, values)], token));
        await BlockedAsync(() => app.DeleteAsync(row.Table, id, token));
        await BlockedAsync(() => app.UpsertAsync(row.Table, ["smp_title"], values, token));
        await BlockedAsync(() => app.UpsertManyAsync(row.Table, ["smp_title"], [values], token));
        await BlockedAsync(() => app.LinkAsync(row, "link", row, token));
        await BlockedAsync(() => app.UnlinkAsync(row, "link", row, token));
        Assert.Contains("SharesRecordCheck", Assert.Throws<InvalidOperationException>(() => call.BeginDataverseEffect("test")).Message, StringComparison.Ordinal);
        Assert.Empty(world.Dataverse.Requests.Operations);
        Assert.False(call.Effects.Possible);
    }

    private static async Task BlockedAsync(Func<Task> violation) =>
        Assert.Contains("SharesRecordCheck", (await Assert.ThrowsAsync<InvalidOperationException>(violation)).Message, StringComparison.Ordinal);
}
