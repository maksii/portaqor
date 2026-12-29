using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.Admin;
using Portaqor.Configuration;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed class StaffSessionTests(PostgresFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("00:05:00", 1)]
    [InlineData("00:00:00", 2)]
    public async Task Looking_again_does_not_spend_a_database_trip_on_an_unchanged_last_seen_time(string roleCache, int trips)
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:RoleCache"] = roleCache });
        var browser = await site.SignInAsync(StaffSite.Ana);
        var services = site.Product.Services;
        var database = new CountOpens(services.GetRequiredService<IDatabase>());
        var sessions = new StaffSessions(database, services.GetRequiredService<StaffRoles>(), services.GetRequiredService<PortaqorSettings>());
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = $"{StaffSessions.Cookie}={browser.Session}";

        const int visits = 16;
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < visits; i++) Assert.NotNull(await sessions.FindAsync(http, StaffUse.Look, Token));
        TestContext.Current.TestOutputHelper?.WriteLine($"{visits} visits, {database.Count} database trips in {watch.ElapsedMilliseconds} ms.");
        Assert.Equal(visits * trips, database.Count);
    }

    private sealed class CountOpens(IDatabase database) : IDatabase
    {
        public int Count { get; private set; }

        public NpgsqlDataSource Source => database.Source;

        public NpgsqlDataSource Unprepared => database.Unprepared;

        public bool IsAvailable => database.IsAvailable;

        public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
        {
            Count++;
            return database.OpenAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task A_shorter_lifetime_applies_to_existing_sessions_and_offline_access_can_be_refused()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Portaqor:Admin:SessionLifetime"] = "00:30:00", ["Portaqor:Admin:RoleCache"] = "00:00:00", ["Portaqor:Admin:OfflineRoleAge"] = "00:00:00",
        });
        var browser = await site.SignInAsync(StaffSite.Ana);
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT expires_at <= now() + interval '30 minutes' FROM portaqor.staff_session"));
        site.Dataverse.Available = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.OpenAsync("/admin/jobs")).Status);
        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET created_at = now() - interval '31 minutes', expires_at = now() + interval '4 hours'");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task A_removed_administrator_is_refused_and_audited_at_the_next_change()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var other = await site.SignInAsync(StaffSite.Ana);
        var user = site.Dataverse.Rows("systemuser").Single(row => row["azureactivedirectoryobjectid"] is Guid id && id == StaffSite.Ana.ObjectId).Id;
        site.Dataverse.Unlink("systemuserroles_association", user, site.Dataverse.Role("Portaqor Admin").Id);

        var answer = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued);

        Assert.Equal((HttpStatusCode.Forbidden, "Your Portaqor role was removed. Nothing was changed."), answer);
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        var entry = await site.Source.AuditAsync("job.cancel");
        Assert.Equal((StaffSite.Ana.ObjectId.ToString("D"), "denied"), (entry.Person, entry.Outcome));
        // In every browser, also for looking.
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/admin")).StatusCode);
    }

    /// <summary>An upgrade must not send people away who only read. Whoever wants an earlier end sets one.</summary>
    [Fact]
    public async Task Without_the_setting_a_session_lasts_until_eight_hours_after_the_sign_in()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Vik);

        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET seen_at = now() - interval '7 hours'");
        var text = (await browser.OpenAsync("/admin/sessions")).Text;
        Assert.Contains("A session ends 8 hours after the sign-in.", text, StringComparison.Ordinal);

        await site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET expires_at = now() - interval '1 second'");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin")).StatusCode);
    }

    [Fact]
    public async Task Without_an_action_a_session_ends_and_the_refresh_of_the_overview_is_none()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:IdleTimeout"] = "00:20:00" });
        var browser = await site.SignInAsync(StaffSite.Vik);

        await AwayAsync(19);
        Assert.Equal(HttpStatusCode.OK, await RefreshAsync());
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT seen_at < now() - interval '18 minutes' FROM portaqor.staff_session"));
        Assert.Contains("A session ends 20 min 0 s after the last action and 8 hours after the sign-in.", (await browser.OpenAsync("/admin/sessions")).Text, StringComparison.Ordinal);
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT seen_at > now() - interval '1 minute' FROM portaqor.staff_session"));

        await AwayAsync(21);
        Assert.Equal(HttpStatusCode.Unauthorized, await RefreshAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/admin")).StatusCode);

        Task<int> AwayAsync(int minutes) => site.Source.ExecuteAsync("UPDATE portaqor.staff_session SET seen_at = now() - $1", TimeSpan.FromMinutes(minutes));

        async Task<HttpStatusCode> RefreshAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(site.Address, "/admin"));
            request.Headers.Add("X-Portaqor-Staff", "1");
            using var response = await browser.SendAsync(request);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task An_administrator_ends_every_session_of_a_person_and_only_administrators_read_names()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var (first, second) = (await site.SignInAsync(StaffSite.Vik), await site.SignInAsync(StaffSite.Vik));
        var admin = await site.SignInAsync(StaffSite.Ana);

        var text = (await admin.OpenAsync("/admin/sessions")).Text;
        Assert.Contains("Vik Viewer", text, StringComparison.Ordinal);
        Assert.Contains($"/admin/api/staff/{StaffSite.Vik.ObjectId:D}/end", text, StringComparison.Ordinal);
        text = (await first.OpenAsync("/admin/sessions")).Text;
        Assert.DoesNotContain("Ana Admin", text, StringComparison.Ordinal);
        Assert.Contains(StaffSite.Ana.ObjectId.ToString("D"), text, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/admin/api/staff/{StaffSite.Vik.ObjectId:D}/end", new { reason = "INC-7" })).Status);
        Assert.Equal(HttpStatusCode.Redirect, (await first.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await second.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/admin")).StatusCode);
        Assert.Contains(StaffSite.Vik.ObjectId.ToString("D"), (await site.Source.AuditAsync("session.end")).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_in_being_refused_and_signing_out_are_audited()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Vik);
        var entry = await site.Source.AuditAsync("sign_in");
        Assert.Equal((StaffSite.Vik.ObjectId.ToString("D"), "succeeded"), (entry.Person, entry.Outcome));

        site.Provider.Person = StaffSite.Nora;
        Assert.Equal(HttpStatusCode.Forbidden, (await site.Browser().OpenAsync("/admin")).Status);
        entry = await site.Source.AuditAsync("sign_in");
        Assert.Equal((StaffSite.Nora.ObjectId.ToString("D"), "denied"), (entry.Person, entry.Outcome));

        await browser.PostAsync("/admin/api/sign-out");
        entry = await site.Source.AuditAsync("sign_out");
        Assert.Equal((StaffSite.Vik.ObjectId.ToString("D"), "succeeded"), (entry.Person, entry.Outcome));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reason_goes_into_the_audit_and_can_be_required(bool required)
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:RequireReason"] = required ? "true" : "false" });
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var address = $"/admin/api/jobs/{StoredWorld.Queued}/cancel";

        if (required)
        {
            Assert.Equal((HttpStatusCode.BadRequest, "Enter a reason or a ticket number."), await browser.PostAsync(address, StaffChanges.CancelQueued));
            Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        }

        Assert.Equal((HttpStatusCode.BadRequest, "Use at most 200 characters."), await browser.PostAsync(address, new { state = "queued", attempt = 0, reason = new string('x', 201) }));
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(address, new { state = "queued", attempt = 0, reason = "INC-42 <b>x</b> password=hidden-value" })).Status);
        var text = (await browser.OpenAsync("/admin/audit?operation=staff%20job.cancel")).Text;
        Assert.Contains("Reason: INC-42 &lt;b&gt;x&lt;/b&gt; password=[removed]", text, StringComparison.Ordinal);
        Assert.Contains(required ? "Reason or ticket number</label>" : "Reason or ticket number (optional)</label>", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Names_of_environments_need_a_session_and_text_cannot_turn_around()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        Assert.DoesNotContain("<bdi>main</bdi>", (await site.Browser().OpenAsync("/admin/signed-out")).Text, StringComparison.Ordinal);
        site.Provider.Person = StaffSite.Nora;
        Assert.DoesNotContain("<bdi>main</bdi>", (await site.Browser().OpenAsync("/admin")).Text, StringComparison.Ordinal);

        var browser = await site.SignInAsync(StaffSite.Vik);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET step = 'photo' || U&'\\202E' || 'gnp.exe' WHERE id = $1", StoredWorld.Running);
        foreach (var address in new[] { "/admin/jobs", $"/admin/jobs/{StoredWorld.Running}" })
        {
            var text = (await browser.OpenAsync(address)).Text;
            Assert.Contains("<bdi>main</bdi>", text, StringComparison.Ordinal);
            Assert.Contains("photo\uFFFDgnp.exe", text, StringComparison.Ordinal);
            Assert.DoesNotContain('\u202E', text);
            Assert.DoesNotContain('\u202E', WebUtility.HtmlDecode(text));
            Assert.DoesNotContain("&#x202E", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\u202E", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Staff_sign_in_while_many_other_requests_wait_for_dataverse()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var budget = site.Product.Services.GetRequiredService<DataverseClient>().Budget(site.Product.Services.GetRequiredService<SiteRegistry>().Primary, DataversePurpose.Pages);
        site.Dataverse.Limits.RecommendedRequests = 1;
        budget.Recommend(1);
        using var place = await budget.EnterAsync(new DataverseLane(null, false, false), TimeSpan.FromSeconds(1), Token);
        var waiting = budget.EnterAsync(new DataverseLane(null, false, false), TimeSpan.FromMinutes(1), Token).AsTask();

        await site.SignInAsync(StaffSite.Vik).WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.False(waiting.IsCompleted);
        place.Dispose();
        (await waiting).Dispose();
    }
}
