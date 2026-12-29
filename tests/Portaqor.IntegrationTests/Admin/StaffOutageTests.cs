using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed class StaffOutageTests(PostgresFixture postgres)
{
    [Fact]
    public async Task While_dataverse_is_away_staff_look_for_one_hour_and_start_nothing()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        site.Dataverse.Available = false;

        // Within five minutes nobody asks Dataverse for a page. What starts something always needs its answer.
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(4));
        Assert.DoesNotContain("cannot confirm your role", (await browser.OpenAsync("/admin/jobs")).Text, StringComparison.Ordinal);
        var (status, message) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Failed}/retry", new { revision = 1 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal(
            "Dataverse is unavailable. Portaqor could not confirm your role. Nothing was changed. You can still cancel jobs, pause receivers, and end sessions or detailed logging.",
            message);
        Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        Assert.Equal("denied", (await site.Source.AuditAsync("job.retry")).Outcome);

        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(59));
        var (look, _, text) = await browser.OpenAsync("/admin/jobs");
        Assert.Equal(HttpStatusCode.OK, look);
        Assert.Contains("FA1K-ED01", text, StringComparison.Ordinal);
        Assert.Contains("you can only cancel jobs, pause receivers, and end sessions or detailed logging right now", text, StringComparison.Ordinal);

        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(61));
        (look, _, text) = await browser.OpenAsync("/admin/jobs");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, look);
        Assert.DoesNotContain("FA1K-ED01", text, StringComparison.Ordinal);

        // Nobody new comes in.
        site.Provider.Person = StaffSite.Vik;
        var other = site.Browser();
        (look, _, text) = await other.OpenAsync("/admin");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, look);
        Assert.Contains("Staff sign-in is temporarily unavailable.", text, StringComparison.Ordinal);
        Assert.Null(other.Session);

        // The session is still there when Dataverse is back. Another instance does not wait for the pause of this one.
        site.Dataverse.Available = true;
        await using var second = await site.Product.StartAnotherAsync();
        var later = site.Browser(second);
        later.Session = browser.Session;
        Assert.Equal(HttpStatusCode.OK, (await later.PostAsync($"/admin/api/jobs/{StoredWorld.Failed}/retry", new { revision = 1 })).Status);
    }

    /// <summary>An outage is when somebody must be able to stop something. It takes a role that Dataverse confirmed within the last hour.</summary>
    [Fact]
    public async Task While_dataverse_is_away_an_administrator_can_stop_things_and_the_audit_says_how_old_the_role_was()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var (admin, viewer) = (await site.SignInAsync(StaffSite.Ana), await site.SignInAsync(StaffSite.Vik));
        site.Dataverse.Available = false;
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(58));

        var text = (await admin.OpenAsync($"/admin/jobs/{StoredWorld.Queued}")).Text;
        Assert.Contains("Cancel job", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Detailed logging</a></div>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Retry failed job", (await admin.OpenAsync($"/admin/jobs/{StoredWorld.Failed}")).Text, StringComparison.Ordinal);
        text = (await admin.OpenAsync("/admin/webhooks")).Text;
        Assert.Contains("/crm/pause", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/erp/resume", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Cancel job", (await viewer.OpenAsync($"/admin/jobs/{StoredWorld.Queued}")).Text, StringComparison.Ordinal);

        string[] stops = ["job.cancel", "webhook.pause", "session.end", "log.end"];
        foreach (var (address, body, name) in StaffChanges.All)
        {
            // Somebody without the role gets no further than on any other day.
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(address, body)).Status);
            var (status, message) = await admin.PostAsync(address, body);
            Assert.True(status == (stops.Contains(name) ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable), $"{name}: {status} {message}");
            var entry = await site.Source.AuditAsync(name);
            Assert.Equal(stops.Contains(name) ? "succeeded" : "denied", entry.Outcome);
            if (stops.Contains(name)) Assert.Matches("Dataverse was unavailable. It confirmed the role 5[89] min 0 s before.", entry.Detail);
        }

        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(61));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.PostAsync($"/admin/api/jobs/{StoredWorld.Running}/cancel", new { state = "running", attempt = 1 })).Status);
        Assert.False(await site.Source.ScalarAsync<bool>("SELECT cancel_requested_at IS NOT NULL FROM portaqor.job WHERE id = $1", StoredWorld.Running));
    }

    /// <summary>One browser has learned of the new role, by asking or by signing in. The other one must not go on with the old role in the outage.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_role_that_one_browser_learns_counts_in_every_browser_of_the_person(bool signsIn)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var (first, second) = (await site.SignInAsync(StaffSite.Ana), await site.SignInAsync(StaffSite.Ana));
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(20));
        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);
        site.Dataverse.Link("systemuserroles_association", user, site.Dataverse.Role("Portaqor Viewer").Id);
        if (signsIn) await site.SignInAsync(StaffSite.Ana);
        else await second.OpenAsync("/admin/jobs");
        site.Dataverse.Available = false;

        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued)).Status);
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
    }

    [Theory]
    [InlineData(61, HttpStatusCode.ServiceUnavailable)]
    [InlineData(6, HttpStatusCode.OK)]
    public async Task A_failed_role_check_uses_the_current_role_and_its_age(int minutes, HttpStatusCode expected)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(59));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = PauseUserLookupAsync(site, resume.Task);
        site.Dataverse.Faults.Add(Fault.Error(403, "0x80040220", "Cannot read roles."), request => request.Address.Contains("RetrieveAadUserRoles", StringComparison.Ordinal));

        var page = browser.OpenAsync("/admin");
        try
        {
            await started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET role = 'viewer', role_checked_at = now() - $1", TimeSpan.FromMinutes(minutes));
        }
        finally
        {
            resume.SetResult();
        }

        var (status, _, text) = await page;
        Assert.Equal(expected, status);
        if (status is HttpStatusCode.OK)
        {
            Assert.Contains("Viewer", text, StringComparison.Ordinal);
            Assert.Contains("nothing can be changed right now", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_delayed_admin_answer_cannot_restore_a_role_another_instance_already_changed()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await using var second = await site.Product.StartAnotherAsync();
        var other = site.Browser(second);
        other.Session = browser.Session;
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(6));

        // The first instance already has the admin role but still waits for the enabled user.
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = PauseUserLookupAsync(site, resume.Task);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Dataverse.Faults.Add(Fault.ChangedBody(body =>
        {
            read.SetResult();
            return body;
        }), request => request.Address.Contains("RetrieveAadUserRoles", StringComparison.Ordinal), times: 1);

        var page = browser.OpenAsync("/admin");
        try
        {
            await Task.WhenAll(started, read.Task).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
            site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);
            site.Dataverse.Link("systemuserroles_association", user, site.Dataverse.Role("Portaqor Viewer").Id);
            Assert.Contains("Viewer", (await other.OpenAsync("/admin")).Text, StringComparison.Ordinal);
        }
        finally
        {
            resume.SetResult();
        }

        Assert.Contains("Viewer", (await page).Text, StringComparison.Ordinal);
        Assert.Equal("viewer", await site.Source.ScalarAsync<string>("SELECT role FROM portaqor.staff_session"));
    }

    private static Task PauseUserLookupAsync(StaffSite site, Task resume)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Dataverse.Faults.Add(Fault.Until(resume), request =>
            (request.Table == "systemuser" || request.Parts.Any(part => part.Table == "systemuser")) && started.TrySetResult(), times: 1);
        return started.Task;
    }

    /// <summary>Ending a session needs the database only. Somebody who leaves a shared computer must be able to, whatever else is away.</summary>
    [Fact]
    public async Task Staff_can_sign_out_however_long_dataverse_is_away()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        site.Dataverse.Available = false;
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(61));
        var session = browser.Session;

        // A page that is loaded again offers it too.
        var (look, _, text) = await browser.OpenAsync("/admin/jobs");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, look);
        Assert.Contains("data-post=\"/admin/api/sign-out\"", text, StringComparison.Ordinal);

        Assert.Equal((HttpStatusCode.OK, "You are signed out."), await browser.PostAsync("/admin/api/sign-out"));

        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
        site.Dataverse.Available = true;
        await using var second = await site.Product.StartAnotherAsync();
        var later = site.Browser(second);
        later.Session = session;
        Assert.Equal(HttpStatusCode.Redirect, (await later.GetAsync("/admin/jobs")).StatusCode);
        // A visitor without a session is offered nothing.
        site.Dataverse.Available = false;
        (_, _, text) = await site.Browser().OpenAsync("/admin");
        Assert.DoesNotContain("/admin/api/sign-out", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_database_every_address_says_so_and_nothing_changes()
    {
        SwitchedDatabase? database = null;
        await using var site = await StaffSite.StartAsync(
            postgres, services: services => services.AddSingleton<IDatabase>(provider => database = new SwitchedDatabase(provider.GetRequiredService<PostgresDatabase>())));
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        database!.IsAway = true;

        var (status, _, text) = await browser.OpenAsync("/admin/jobs");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("Portaqor could not reach the database or Dataverse.", text, StringComparison.Ordinal);
        var (refused, message) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused);
        Assert.Contains("Nothing was changed", message, StringComparison.Ordinal);
        (status, _, text) = await site.Browser().OpenAsync("/admin/sign-in");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("Staff sign-in is temporarily unavailable.", text, StringComparison.Ordinal);

        database.IsAway = false;
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued)).Status);
    }

    [Fact]
    public async Task Before_the_start_is_checked_nothing_opens()
    {
        await using var site = await StaffSite.StartAsync(postgres, services: services => services.AddSingleton<IStartupCheck, EndlessCheck>());
        var browser = site.Browser();

        var (status, address, text) = await browser.OpenAsync("/admin/jobs");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "/admin/jobs"), (status, address.AbsolutePath));
        Assert.Contains("Not available right now", text, StringComparison.Ordinal);
        Assert.Contains("Portaqor is still starting. Try again in a moment.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Dataverse", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.OpenAsync("/admin/sign-in")).Status);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "Portaqor is still starting. Try again in a moment."), await browser.PostAsync("/admin/api/sign-out"));
        // The page that says so has its style.
        Assert.Equal(HttpStatusCode.OK, (await browser.OpenAsync("/admin/assets/staff.css")).Status);
    }

    [Fact]
    public async Task A_role_that_was_taken_away_ends_pages_after_five_minutes_and_changes_at_once()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);
        site.Dataverse.Link("systemuserroles_association", user, site.Dataverse.Role("Portaqor Viewer").Id);

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued)).Status);
        Assert.Equal("viewer", await site.Source.ScalarAsync<string>("SELECT role FROM portaqor.staff_session"));

        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));

        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Viewer").Id);
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(5.1));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin/jobs")).StatusCode);
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.staff_session"));
    }

    /// <summary>Dataverse has said that the person has no role. That the database cannot delete the session then changes nothing about it.</summary>
    [Fact]
    public async Task A_person_without_a_role_sees_nothing_while_the_session_cannot_be_deleted()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);
        // As a full disk refuses it.
        await using (var full = site.Source.CreateCommand("""
            CREATE FUNCTION portaqor.disk_full() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION USING ERRCODE = '53100'; END $$;
            CREATE TRIGGER disk_full BEFORE DELETE ON portaqor.staff_session FOR EACH ROW EXECUTE FUNCTION portaqor.disk_full()
            """))
            await full.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await site.Source.AgeRoleAsync(TimeSpan.FromMinutes(6));

        var (status, _, text) = await browser.OpenAsync("/admin/jobs");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.DoesNotContain("FA1K-ED01", text, StringComparison.Ordinal);
    }

    /// <summary>The real one until somebody switches it off.</summary>
    private sealed class SwitchedDatabase(PostgresDatabase database) : IDatabase
    {
        public bool IsAway { get; set; }

        public NpgsqlDataSource Source => IsAway ? throw Away() : database.Source;

        public NpgsqlDataSource Unprepared => IsAway ? throw Away() : database.Unprepared;

        public bool IsAvailable => !IsAway && database.IsAvailable;

        public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) => IsAway ? throw Away() : database.OpenAsync(cancellationToken);

        private static PortaqorException Away() => new(ErrorCode.Unavailable, "PostgreSQL cannot be reached.");
    }

    private sealed class EndlessCheck : IStartupCheck
    {
        public int Order => 60;

        public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
        {
            report.Waiting("Something is not there yet.");
            return Task.CompletedTask;
        }
    }
}
