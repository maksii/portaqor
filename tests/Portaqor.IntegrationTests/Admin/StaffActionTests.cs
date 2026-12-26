using System.Net;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed class StaffActionTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Every_change_works_once_and_every_attempt_is_audited()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var person = StaffSite.Ana.ObjectId.ToString("D");
        await StaffChanges.SucceedAsync(site.Product.Services, site.Source, browser, StaffSite.Ana.ObjectId);

        Assert.Equal("cancelled", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal($"staff:{person}", await site.Source.ScalarAsync<string>("SELECT cancel_requested_by FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        Assert.Equal((StoredWorld.Queued, "QVEV-ED01"), await JobOfAsync("job.cancel"));
        Assert.Equal((StoredWorld.Failed, "FA1K-ED01"), await JobOfAsync("job.retry"));
        // The retried job stays the contact's own, and the audit says who started it again.
        Assert.Equal($"contact/{StoredWorld.Contact}/customers", await site.Source.ScalarAsync<string>("SELECT originator_kind || '/' || contact_id || '/' || site FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        Assert.Equal(person, (await site.Source.AuditAsync("job.retry")).Person);
        var started = (await site.Source.AuditAsync("schedule.run")).Job!.Value;
        Assert.Equal("schedule/nightly", await site.Source.ScalarAsync<string>("SELECT originator_kind || '/' || originator_name FROM portaqor.job WHERE id = $1", started));
        Assert.Contains("Delivery " + StoredWorld.Delivery, (await site.Source.AuditAsync("webhook.send_again")).Detail!, StringComparison.Ordinal);
        Assert.NotEqual(StoredWorld.Sending, await site.Source.ScalarAsync<Guid>("SELECT job_id FROM portaqor.webhook_delivery WHERE id = $1", StoredWorld.Delivery));
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT paused_at IS NULL AND changed_by = $1 FROM portaqor.webhook_endpoint", $"staff:{person}"));
        Assert.Contains("Receiver erp", (await site.Source.AuditAsync("webhook.resume")).Detail!, StringComparison.Ordinal);
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT count(*) = 1 AND bool_and(kind = 'contact' AND contact_id = $1 AND expires_at BETWEEN now() + interval '235 minutes' AND now() + interval '4 hours') FROM portaqor.log_switch", StoredWorld.Contact));
        // Erasing a contact looks for the ID in its own column only.
        var log = await site.Source.AuditAsync("log.detail");
        Assert.DoesNotContain(StoredWorld.Contact.ToString("D"), log.Detail!, StringComparison.Ordinal);
        Assert.Equal(StoredWorld.Contact, await site.Source.ScalarAsync<Guid>("SELECT record_id FROM portaqor.audit_entry WHERE reference = $1", log.Reference!));

        await StaffChanges.ConflictAsync(site.Source, browser, StaffSite.Ana.ObjectId);

        async Task<(Guid, string)> JobOfAsync(string action) => await site.Source.AuditAsync(action) is var entry ? (entry.Job!.Value, entry.Reference!) : default;
    }

    [Fact]
    public async Task A_message_of_a_receiver_that_was_removed_is_not_said_to_be_on_its_way()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await using (var removed = site.Source.CreateCommand("UPDATE portaqor.webhook_delivery SET endpoint = 'gone'"))
            await removed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        var (status, message) = await browser.PostAsync($"/admin/api/deliveries/{StoredWorld.Delivery}/send");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("not in the configuration any more", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_log_says_about_staff_names_the_environment_the_site_and_the_originator()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var originator = $"staff:{StaffSite.Ana.ObjectId:D}";
        var cancel = $"/admin/api/jobs/{StoredWorld.Queued}/cancel";

        await browser.PostAsync(cancel, new { });
        await browser.PostAsync(cancel, new { });
        await browser.PostAsync(cancel, new { }, request => request.Headers.Remove("X-Portaqor-Staff"));

        Assert.All(
            ["signed in as", "did job.cancel", "tried job.cancel", "did not come from the staff page"],
            what =>
            {
                var line = Assert.Single(site.Product.Logs.Entries, entry => entry.Contains(what, StringComparison.Ordinal));
                Assert.Contains("main/", line, StringComparison.Ordinal);
                Assert.Contains(originator, line, StringComparison.Ordinal);
            });
        Assert.All(
            site.Product.Logs.Entries.Where(entry => entry.Contains("job.cancel", StringComparison.Ordinal)),
            line => Assert.Contains("main/customers", line, StringComparison.Ordinal));
        // The forged one was made with the session of Ana, and it says from where.
        Assert.Contains(", from ", Assert.Single(site.Product.Logs.Entries, entry => entry.Contains("did not come from", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_viewer_changes_nothing_at_any_address()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Vik);
        await StaffChanges.RefusedToViewerAsync(site.Product.Services, site.Source, browser, StaffSite.Vik.ObjectId);
    }

    [Theory]
    [InlineData("site", "cross-site")]
    [InlineData("site", "same-site")]
    [InlineData("site", "none")]
    [InlineData("site", null)]
    [InlineData("origin", "https://portal.example.test")]
    [InlineData("origin", "null")]
    [InlineData("origin", "http://staff.example.test")]
    [InlineData("origin", null)]
    [InlineData("header", null)]
    [InlineData("content", "text/plain")]
    [InlineData("content", "application/x-www-form-urlencoded")]
    public async Task A_forged_request_changes_nothing(string part, string? value)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var before = await StaffChanges.StateAsync(site.Source);

        foreach (var address in StaffChanges.All.Select(change => change.Address).Append("/admin/api/sign-out"))
        {
            var (status, message) = await browser.PostAsync(address, new { }, request =>
            {
                if (part == "content")
                {
                    request.Content = new StringContent("{}", System.Text.Encoding.UTF8, value!);
                    return;
                }

                var name = part switch { "site" => "Sec-Fetch-Site", "origin" => "Origin", _ => "X-Portaqor-Staff" };
                request.Headers.Remove(name);
                if (value is not null) request.Headers.Add(name, value);
            });
            Assert.Equal((HttpStatusCode.Forbidden, "This request did not come from the staff page."), (status, message));
        }

        Assert.Equal(before, await StaffChanges.StateAsync(site.Source));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/admin")).StatusCode);
    }

    [Theory]
    [InlineData("""{"kind":"site","value":"customers","hours":"1"}""", "Choose a contact, an operation or a job.")]
    [InlineData("""{"kind":"7","value":"customers","hours":"1"}""", "Choose a contact, an operation or a job.")]
    [InlineData("""{"kind":"contact","value":"Ada","hours":"1"}""", "Enter the ID of a contact.")]
    [InlineData("""{"kind":"operation","value":"case.delete","hours":"1"}""", "There is no operation with this name.")]
    [InlineData("""{"kind":"job","value":"export","hours":"1"}""", "There is no job with this ID and no job type with this name.")]
    [InlineData("""{"kind":"operation","value":"case.update","hours":"25"}""", "Choose 1 to 24 hours.")]
    [InlineData("""{"kind":"operation","value":"case.update","hours":"0"}""", "Choose 1 to 24 hours.")]
    [InlineData("""{"kind":"operation","value":"case.update","hours":"1","environment":"other"}""", "There is no environment with this name.")]
    [InlineData("""["kind"]""", "The request is not valid.")]
    [InlineData("""{"kind":""", "The request is not valid.")]
    [InlineData("", "The request is not valid.")]
    public async Task Detailed_logging_needs_something_that_exists_and_an_end(string body, string message)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);

        var answer = await browser.PostAsync("/admin/api/logging", change: request => request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal((HttpStatusCode.BadRequest, message), answer);
        Assert.Equal(0, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.log_switch"));
        Assert.Equal("failed", (await site.Source.AuditAsync("log.detail")).Outcome);
    }

    [Theory]
    [InlineData("""{"kind":"\ud800"}""")]
    [InlineData("""{"\ud800":1}""")]
    public async Task Half_a_character_leaves_an_audit_entry_like_every_attempt(string body)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var (status, _) = await browser.PostAsync("/admin/api/logging", change: request => request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("denied", (await site.Source.AuditAsync("log.detail")).Outcome);
    }

    [Fact]
    public async Task A_change_and_its_audit_entry_are_stored_together_or_not_at_all()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await site.Source.ExecuteAsync("ALTER TABLE portaqor.audit_entry ADD CONSTRAINT no_more CHECK (operation <> 'staff job.cancel') NOT VALID");

        var (status, _) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel");

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
    }

    [Fact]
    public async Task Two_people_who_start_the_same_schedule_start_it_once()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => browser.PostAsync("/admin/api/schedules/nightly/run")));

        Assert.Equal([HttpStatusCode.OK, .. Enumerable.Repeat(HttpStatusCode.Conflict, 5)], answers.Select(answer => answer.Status).Order());
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE originator_name = 'nightly' AND finished_at IS NULL"));
    }
}
