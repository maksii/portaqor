using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Hosting;
using Portaqor.Tether;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>What Tether finds before the service starts, and what it says about its health.</summary>
public sealed class CheckTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<StartupReport> RunAsync<TCheck>(TetherWorld world)
        where TCheck : IEnvironmentCheck
    {
        var report = new StartupReport();
        await world.Services.GetServices<IEnvironmentCheck>().OfType<TCheck>().Single().CheckAsync(report, world.Environment, Token);
        return report;
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Staging", false, true)]
    [InlineData("Development", false, false)]
    [InlineData("Production", true, true)]
    [InlineData("Development", true, false)]
    public async Task A_system_administrator_is_refused_except_in_development(string environment, bool throughTeam, bool isError)
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        await using var world = await TetherWorld.StartAsync(dataverse: dataverse, environmentName: environment);
        Assert.Empty((await RunAsync<SignInCheck>(world)).Errors);

        var user = dataverse.Rows("systemuser").Single(row => Equals(row["fullname"], "jobs")).Id;
        // In another language, and in a copy for another business unit, only the template is the same.
        var role = dataverse.AddRole("Systemadministrator").Grant(Rights.All, "account");
        dataverse.Update("role", role.Id, new { roletemplateid = Guid.Parse("627090ff-40a3-4053-8790-584edc5be201") });
        if (throughTeam) dataverse.Team("Administrators", [user], role);
        else dataverse.Link("systemuserroles_association", user, dataverse.Administrator.Id);
        var report = await RunAsync<SignInCheck>(world);

        var text = Assert.Single(isError ? report.Errors : report.Warnings);
        Assert.Contains("for jobs is a System Administrator", text, StringComparison.Ordinal);
        Assert.Empty(isError ? report.Warnings : report.Errors);
    }

    [Fact]
    public async Task Every_wrong_name_is_named_at_once()
    {
        await using var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Table("smp_Remote", t => t.Text("smp_Code").OfKind("Virtual"), name: "smp_Name");
        dataverse.Table("smp_Loose", t => t.Text("smp_Code").OptimisticConcurrency(false), name: "smp_Name");
        dataverse.Role("Portaqor").Grant(Rights.All, "smp_remote", "smp_loose");
        await using var world = await TetherWorld.StartAsync(p =>
        {
            p.Operation<None, None>("wrong.table").OnRecord("smp_nothing", _ => Guid.Empty, Privilege.Read).Reads("smp_name").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong.column").OnRecord("smp_case", _ => Guid.Empty, Privilege.Write).Reads("smp_title", "smp_missing").Writes("smp_absent", "createdon").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong.join").OnRecord("smp_case", _ => Guid.Empty, Privilege.Read).ReadsFrom("account", "nothing").ReadsFrom("smp_gone", "x").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong.lookup").OnRecord("smp_case", _ => Guid.Empty, Privilege.Write).Lookup("smp_lost", "account", rule: Rule.SignedIn()).Lookup("smp_accountid", "smp_lostaccount", rule: Rule.SignedIn()).Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong.virtual").OnRecord("smp_remote", _ => Guid.Empty, Privilege.Write).Writes("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("wrong.versions").OnRecord("smp_loose", _ => Guid.Empty, Privilege.Write).Writes("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("right.create").OnCreate("smp_loose").Writes("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.Operation<None, None>("right.read").OnRecord("smp_remote", _ => Guid.Empty, Privilege.Read).Reads("smp_code").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException());
            p.StampOriginator("smp_void", "smp_by");
            p.Files("wrong.files", "smp_task").Allow(Rule.SignedIn()).Notes(Rule.SignedIn()).Can(FileActions.List);
            p.Files("right.files", "account").Allow(Rule.SignedIn()).Notes(Rule.SignedIn()).Can(FileActions.List);
            p.CatchUp("wrong.sync", "smp_case").Reads("smp_title", "smp_none").Every("*/5 * * * *").Handle((_, _, _) => throw new NotSupportedException());
        }, dataverse);

        var errors = (await RunAsync<NamesCheck>(world)).Errors;

        Assert.Equal(
            [
                "StampOriginator(smp_void): the table does not exist.",
                "catch-up wrong.sync: 'smp_case' has no column 'smp_none'.",
                "catch-up wrong.sync: change tracking is off for 'smp_case'. Switch it on in Dataverse.",
                "files wrong.files: 'smp_task' has no notes. Enable attachments for this table.",
                "operation wrong.column: 'smp_case' has no column 'smp_absent'.",
                "operation wrong.column: 'smp_case' has no column 'smp_missing'.",
                "operation wrong.column: the column 'createdon' of 'smp_case' cannot be written.",
                "operation wrong.join: 'account' has no column 'nothing'.",
                "operation wrong.join: the table 'smp_gone' does not exist, or the application user may not read its definition.",
                "operation wrong.lookup: 'smp_case' has no column 'smp_lost'.",
                "operation wrong.lookup: the table 'smp_lostaccount' does not exist, or the application user may not read its definition.",
                "operation wrong.table: the table 'smp_nothing' does not exist, or the application user may not read its definition.",
                "operation wrong.versions: rows of 'smp_loose' have no versions, so a change by somebody else would not be noticed. They are only read and created.",
                "operation wrong.virtual: 'smp_remote' is a virtual table and is only read.",
            ],
            errors.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Without_an_answer_the_checks_wait_and_do_not_fail()
    {
        await using var world = await TetherWorld.StartAsync(p =>
            p.Operation<None, None>("read").OnRecord("smp_case", _ => Guid.Empty, Privilege.Read).Reads("smp_title").Allow(Rule.SignedIn()).Handle((_, _, _) => throw new NotSupportedException()));
        world.Dataverse.Available = false;

        // The host counts this as waiting, and only this.
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => RunAsync<SignInCheck>(world))).Code);
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => RunAsync<NamesCheck>(world))).Code);

        world.Dataverse.Available = true;
        Assert.Empty((await RunAsync<SignInCheck>(world)).Errors);
        Assert.Empty((await RunAsync<NamesCheck>(world)).Errors);
    }

    [Fact]
    public async Task Health_asks_only_when_nobody_else_did_and_shows_the_limits()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Limits.RecommendedRequests = 7;
        await using var world = await TetherWorld.StartAsync(dataverse: dataverse, time: time);
        var health = world.Services.GetServices<IDependencyHealth>().Single(health => health.Name == "dataverse");
        Assert.Equal(0, health.Usage["dataverse.main.pages.running"]);

        // One question for each of the two application users.
        Assert.True(await health.IsAvailableAsync(Token));
        Assert.Equal(["jobs", "pages"], dataverse.Requests.All.Select(request => request.Caller).Order(StringComparer.Ordinal));
        Assert.True(await health.IsAvailableAsync(Token));
        Assert.Equal(2, dataverse.Requests.Count);
        Assert.Equal(7, health.Usage["dataverse.main.pages.limit"]);
        Assert.InRange(health.Usage["dataverse.main.pages.remaining_requests"], 1, 6000);

        time.Advance(TimeSpan.FromSeconds(16));
        dataverse.Available = false;
        // No clock moves in this test, so the first wait between two attempts lasts for ever. The caller has a limit.
        using var limit = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<Exception>(() => health.IsAvailableAsync(limit.Token).AsTask());
        dataverse.Available = true;
        Assert.True(await health.IsAvailableAsync(Token));

        // Somebody else noticed that it is out of service.
        dataverse.Faults.Next(Fault.Unavailable(TimeSpan.FromSeconds(30)));
        await Assert.ThrowsAsync<PortaqorException>(() => ClientTests.ReadAsync(world));
        Assert.False(await DependencyStates.AskAsync(health, Token));
        Assert.Equal(30, health.Usage["dataverse.main.pages.pause_seconds"]);
    }
}
