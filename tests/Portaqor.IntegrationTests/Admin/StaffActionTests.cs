using System.Net;
using System.Text.RegularExpressions;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

public sealed class StaffActionTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disabled_actions_have_no_buttons_and_direct_POSTs_are_denied_and_audited(bool all)
    {
        var settings = all ? new Dictionary<string, string?> { ["Portaqor:Admin:DisabledActions"] = "*" }
            : StaffChanges.All.Index().ToDictionary(item => $"Portaqor:Admin:DisabledActions:{item.Index}", item => (string?)item.Item.Name);
        await using var site = await StaffSite.StartAsync(postgres, settings);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);
        foreach (var address in new[] { $"jobs/{StoredWorld.Failed}", $"jobs/{StoredWorld.Queued}", $"jobs/{StoredWorld.Succeeded}", "audit", "problems", "logging", "schedules", "sessions", "webhooks" })
        {
            var text = (await browser.OpenAsync("/admin/" + address)).Text;
            foreach (var change in StaffChanges.All)
                Assert.DoesNotContain(change.Address.Split('?')[0], text, StringComparison.Ordinal);
        }
        foreach (var (address, body, name) in StaffChanges.All)
        {
            var (status, _) = await browser.PostAsync(address, body);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("denied", (await site.Source.AuditAsync(name)).Outcome);
        }
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
    }

    [Theory]
    [InlineData("0", HttpStatusCode.Forbidden)]
    [InlineData("2", HttpStatusCode.BadRequest)]
    public async Task The_detail_limit_applies_to_staff_buttons_and_direct_POSTs(string hours, HttpStatusCode expected)
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Diagnostics:MaxDetailHours"] = hours });
        var browser = await site.SignInAsync(StaffSite.Ana);
        var page = (await browser.OpenAsync("/admin/logging")).Text;
        Assert.DoesNotContain("24 hours", page, StringComparison.Ordinal);
        if (hours == "0") Assert.DoesNotContain("/admin/api/logging", page, StringComparison.Ordinal);
        else Assert.Contains("2 hours", page, StringComparison.Ordinal);

        var change = StaffChanges.All.Single(change => change.Name == "log.detail");
        Assert.Equal(expected, (await browser.PostAsync(change.Address, change.Body)).Status);
        Assert.Equal(0L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.log_switch"));
    }

    [Fact]
    public async Task Every_change_works_once_and_every_attempt_is_audited()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var person = StaffSite.Ana.ObjectId.ToString("D");
        await StaffChanges.SucceedAsync(site.Product.Services, site.Source, browser, StaffSite.Ana.ObjectId);

        Assert.Equal("cancelled", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal($"staff:{person}", await site.Source.ScalarAsync<string>("SELECT cancel_requested_by FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        // The page of the job says it in the same words: in its facts, and in its timeline for the request and for the end.
        var cancelled = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Queued}")).Text;
        Assert.Equal(3, Regex.Count(cancelled, $"Staff <a class=\"code id\" title=\"{person}\""));
        Assert.DoesNotContain("staff:", cancelled, StringComparison.Ordinal);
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
    public async Task Resuming_a_receiver_stays_in_the_environment_shown_when_the_page_opened()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.webhook_endpoint (environment, site, name, failing_since, failures, paused_at)
            VALUES ('former', 'customers', 'erp', now() - interval '4 days', 24, now() - interval '1 day');
            """);
        var browser = await site.SignInAsync(StaffSite.Ana);
        const string address = "/admin/api/endpoints/customers/erp/resume";
        var page = (await browser.OpenAsync("/admin/webhooks")).Text;
        Assert.Contains("former / customers", page, StringComparison.Ordinal);
        Assert.Single(page.Split('"'), value => value == address);
        Assert.Contains($"data-post=\"{address}\" data-environment=\"main\"", page, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync(address, new { environment = "former" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync(address)).Status);
        Assert.Equal(2L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_endpoint WHERE paused_at IS NOT NULL"));

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(address, new { environment = "main" })).Status);
        Assert.Equal("former", await site.Source.ScalarAsync<string>("SELECT environment FROM portaqor.webhook_endpoint WHERE paused_at IS NOT NULL"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resend_is_audited_against_the_new_delivery_job_even_if_the_old_job_expired(bool expired)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        if (expired) await site.Source.ExecuteAsync("DELETE FROM portaqor.job WHERE id = $1", StoredWorld.Sending);
        var browser = await site.SignInAsync(StaffSite.Ana);

        var pathToJob = $"/admin/jobs/{StoredWorld.Sending}";
        if (!expired) Assert.Contains("href=\"#sending\">Review this delivery", (await browser.OpenAsync(pathToJob)).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/admin/api/deliveries/{StoredWorld.Delivery}/send")).Status);
        if (!expired)
        {
            var previous = (await browser.OpenAsync(pathToJob)).Text;
            Assert.DoesNotContain("#sending", previous, StringComparison.Ordinal);
            Assert.DoesNotContain("Send again", previous, StringComparison.Ordinal);
            Assert.Contains("href=\"/admin/webhooks\"", previous, StringComparison.Ordinal);
        }
        var job = await site.Source.ScalarAsync<Guid>("SELECT job_id FROM portaqor.webhook_delivery WHERE id = $1", StoredWorld.Delivery);
        Assert.NotEqual(StoredWorld.Sending, job);
        var reference = await site.Source.ScalarAsync<string>("SELECT reference FROM portaqor.job WHERE id = $1", job);
        var entry = await site.Source.AuditAsync("webhook.send_again");
        Assert.Equal(job, entry.Job);
        Assert.Equal(reference, entry.Reference);
        foreach (var path in new[] { $"/admin/audit?job={job}", $"/admin/reference?number={reference}" })
            Assert.Contains($"href=\"/admin/jobs/{job}\">staff webhook.send_again", (await browser.OpenAsync(path)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_old_page_cannot_restart_a_later_failure_or_repeat_a_running_jobs_cancellation()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var retry = $"/admin/api/jobs/{StoredWorld.Failed}/retry";
        var cancel = $"/admin/api/jobs/{StoredWorld.Running}/cancel";

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(retry, new { revision = 1 })).Status);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET state = 'failed', finished_at = now(), revision = revision + 1 WHERE id = $1", StoredWorld.Failed);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(retry, new { revision = 1 })).Status);
        Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        Assert.Equal("failed", (await site.Source.AuditAsync("job.retry")).Outcome);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync(retry)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(retry, new { revision = 3 })).Status);

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync(cancel)).Status);
        var seen = new { state = "running", attempt = 1 };
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET attempt = 2, revision = revision + 1 WHERE id = $1", StoredWorld.Running);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(cancel, seen)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(cancel, new { state = "queued", attempt = 2 })).Status);
        var latest = new { state = "running", attempt = 2, revision = 2 };
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET percent = 75, revision = revision + 1 WHERE id = $1", StoredWorld.Running);
        var answers = await Task.WhenAll(browser.PostAsync(cancel, latest), browser.PostAsync(cancel, latest));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(answer => answer.Status).Order());
        Assert.Equal(1L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job_timeline WHERE job_id = $1 AND kind = 'cancel_requested'", StoredWorld.Running));
        Assert.Equal(5L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE job_id = $1 AND operation = 'staff job.cancel'", StoredWorld.Running));
    }

    [Fact]
    public async Task An_ended_upload_and_a_webhook_need_their_own_resubmission_paths()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET file_id = gen_random_uuid() WHERE id = $1", StoredWorld.Failed);
        var browser = await site.SignInAsync(StaffSite.Ana);
        foreach (var (id, advice) in new[] { (StoredWorld.Failed, "upload the file again"), (StoredWorld.Sending, "Send again") })
        {
            var page = (await browser.OpenAsync($"/admin/jobs/{id}")).Text;
            Assert.DoesNotContain("Retry failed job", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Resubmit as new job", page, StringComparison.Ordinal);
            Assert.Contains(advice, page, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{id}/retry", new { revision = 1 })).Status);
            Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", id));
            Assert.Equal(id, (await site.Source.AuditAsync("job.retry")).Job);
        }
    }

    [Fact]
    public async Task A_job_without_its_data_says_so_and_cannot_be_started_again()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET input = NULL, discarded_at = now() WHERE id = $1", StoredWorld.Failed);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var page = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Failed}")).Text;
        Assert.DoesNotContain("Retry failed job", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Resubmit as new job", page, StringComparison.Ordinal);
        Assert.Contains("cannot be started again", page, StringComparison.Ordinal);
        Assert.Contains("Data removed", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Failed}/retry", new { revision = 1 })).Status);
        Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
    }

    [Fact]
    public async Task Retrying_a_visitor_job_cannot_reactivate_an_expired_key()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var id = StoredWorld.Failed;
        await site.Source.ExecuteAsync(
            """
            UPDATE portaqor.job SET is_public = true, public_key_hash = decode('01', 'hex'), originator_kind = 'visitor',
                                    contact_id = NULL, finished_at = now() - interval '2 days' WHERE id = $1
            """, id);
        var page = (await browser.OpenAsync($"/admin/jobs/{id}")).Text;
        Assert.DoesNotContain("Retry failed job", page, StringComparison.Ordinal);
        Assert.Contains("visitor key expired", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{id}/retry", new { revision = 1 })).Status);
        Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", id));
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET finished_at = now() WHERE id = $1", id);
        var active = (await browser.OpenAsync($"/admin/jobs/{id}")).Text;
        Assert.Contains("Retry failed job", active, StringComparison.Ordinal);
        Assert.DoesNotContain("Resubmit as new job", active, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{id}/resubmit", new { revision = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/admin/api/jobs/{id}/retry", new { revision = 1 })).Status);
    }

    [Fact]
    public async Task A_visitor_key_can_expire_while_retry_waits_for_the_job_lock()
    {
        var connection = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { SearchPath = "fake,pg_catalog" };
        await using var site = await StaffSite.StartAsync(postgres, database: connection.ConnectionString);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var id = StoredWorld.Failed;
        await site.Source.ExecuteAsync("""
            CREATE SCHEMA fake;
            CREATE TABLE fake.clock (value timestamptz NOT NULL);
            INSERT INTO fake.clock VALUES (now());
            CREATE FUNCTION fake.clock_timestamp() RETURNS timestamptz LANGUAGE sql VOLATILE AS 'SELECT value FROM fake.clock';
            """);
        await site.Source.ExecuteAsync("""
            UPDATE portaqor.job SET is_public = true, public_key_hash = decode('01', 'hex'), originator_kind = 'visitor',
                                    contact_id = NULL, finished_at = now() WHERE id = $1
            """, id);

        var token = TestContext.Current.CancellationToken;
        await using var owner = await site.Source.OpenConnectionAsync(token);
        await using var transaction = await owner.BeginTransactionAsync(token);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM portaqor.job WHERE id = $1 FOR NO KEY UPDATE", owner, transaction))
        {
            hold.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
            await hold.ExecuteScalarAsync(token);
        }

        var retry = browser.PostAsync($"/admin/api/jobs/{id}/retry", new { revision = 1 });
        await Eventually.TrueAsync(() => site.Source.ScalarAsync<bool>("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid)))
            """, owner.ProcessID));
        await site.Source.ExecuteAsync("UPDATE fake.clock SET value = now() + interval '2 days'");
        await transaction.CommitAsync(token);
        Assert.Equal(HttpStatusCode.Conflict, (await retry).Status);
        Assert.Equal("failed", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", id));
        Assert.Equal("failed", (await site.Source.AuditAsync("job.retry")).Outcome);
    }

    [Fact]
    public async Task Resubmission_remembers_a_public_start_by_a_signed_in_contact_after_the_job_becomes_private()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var id = StoredWorld.Succeeded;
        var page = $"/admin/jobs/{id}";
        var action = $"/admin/api/jobs/{id}/resubmit";
        const string start = "UPDATE portaqor.job SET context = jsonb_build_object('information', '{}'::jsonb, 'publicStart', $2) WHERE id = $1";

        // Legacy contact jobs have no marker and remain eligible.
        Assert.Contains("Resubmit as new job", (await browser.OpenAsync(page)).Text, StringComparison.Ordinal);
        await site.Source.ExecuteAsync(start, id, true);
        var original = (await browser.OpenAsync(page)).Text;
        Assert.DoesNotContain("Resubmit as new job", original, StringComparison.Ordinal);
        Assert.DoesNotContain("Resubmitting repeats every step", original, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(action, new { revision = 1 })).Status);

        await site.Source.ExecuteAsync(start, id, false);
        Assert.Contains("Resubmit as new job", (await browser.OpenAsync(page)).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(action, new { revision = 1 })).Status);
    }

    [Fact]
    public async Task Resubmission_requires_the_original_table_even_when_the_record_id_matches()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var id = StoredWorld.Succeeded;
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET job_type = 'profile', input = '{}', record_id = $2, record_table = 'account' WHERE id = $1", id, StoredWorld.Contact);
        Assert.DoesNotContain("Resubmit as new job", (await browser.OpenAsync($"/admin/jobs/{id}")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{id}/resubmit", new { revision = 1 })).Status);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET record_table = 'contact' WHERE id = $1", id);
        Assert.Contains("Resubmit as new job", (await browser.OpenAsync($"/admin/jobs/{id}")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resubmitting_once_links_a_fresh_job_to_the_original_and_audits_every_attempt()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var source = StoredWorld.Succeeded;
        var address = $"/admin/api/jobs/{source}/resubmit";
        await site.Source.ExecuteAsync("INSERT INTO portaqor.job_step (job_id, name, attempt, result, duration_ms) VALUES ($1, 'done', 1, '{}', 10)", source);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET revision = 1001 WHERE id = $1", source);
        Assert.Contains("data-revision=\"1001\"", (await browser.OpenAsync($"/admin/jobs/{source}")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(address, new { revision = 1 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync(address)).Status);

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => browser.PostAsync(address, new { revision = 1001 })));
        Assert.Equal([HttpStatusCode.OK, .. Enumerable.Repeat(HttpStatusCode.Conflict, 3)], answers.Select(answer => answer.Status).Order());
        var child = await site.Source.ScalarAsync<Guid>("SELECT resubmitted_as FROM portaqor.job WHERE id = $1", source);
        Assert.NotEqual(source, child);
        Assert.Equal(1L, await site.Source.ScalarAsync<long>(
            """
            SELECT count(*) FROM portaqor.job j JOIN portaqor.job s ON s.id = j.resubmitted_from
             WHERE j.id = $1 AND s.id = $2 AND j.input = s.input AND j.contact_id = s.contact_id AND j.reference <> s.reference
               AND j.site = s.site AND j.environment = s.environment AND j.job_version = s.job_version AND s.state = 'succeeded'
               AND j.state = 'queued' AND j.attempt = 0 AND j.result IS NULL AND NOT EXISTS (SELECT 1 FROM portaqor.job_step WHERE job_id = j.id)
            """, child, source));
        Assert.Equal(1L, await site.Source.ScalarAsync<long>(
            """
            SELECT count(*) FROM portaqor.audit_entry WHERE job_id = $1 AND operation = 'staff job.resubmit' AND outcome = 'succeeded'
             AND originator_name = $2 AND strpos(detail::text, $3) > 0
            """, child, StaffSite.Ana.ObjectId.ToString("D"), source.ToString("D")));
        Assert.Equal(5L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE job_id = $1 AND outcome = 'failed'", source));
        Assert.DoesNotContain(StoredWorld.Payload, (await browser.OpenAsync($"/admin/jobs/{child}")).Text, StringComparison.Ordinal);
        var reference = await site.Source.ScalarAsync<string>("SELECT reference FROM portaqor.job WHERE id = $1", child);
        foreach (var path in new[] { $"/admin/audit?job={source}", $"/admin/audit?job={child}", $"/admin/audit?reference={reference}", $"/admin/reference?number={reference}", "/admin/reference?number=D0NE-0001" })
            Assert.Contains($"href=\"/admin/jobs/{child}\">staff job.resubmit", (await browser.OpenAsync(path)).Text, StringComparison.Ordinal);
        await site.Source.ExecuteAsync("DELETE FROM portaqor.job WHERE id = $1", child);
        var retained = (await browser.OpenAsync($"/admin/jobs/{source}")).Text;
        Assert.Contains("no longer stored", retained, StringComparison.Ordinal);
        Assert.DoesNotContain("Resubmit as new job", retained, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_eligible_records_offer_fresh_submission_and_waiting_jobs_can_be_cancelled()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        foreach (var id in new[] { StoredWorld.Queued, StoredWorld.Running, StoredWorld.Waiting, StoredWorld.LastRun, StoredWorld.Received })
        {
            Assert.DoesNotContain("Resubmit as new job", (await browser.OpenAsync($"/admin/jobs/{id}")).Text, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{id}/resubmit", new { revision = 1 })).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Waiting}/cancel", new { state = "waiting", attempt = 0 })).Status);
        Assert.Equal("cancelled", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Waiting));
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET input = NULL WHERE id = $1", StoredWorld.Succeeded);
        Assert.DoesNotContain("Resubmit as new job", (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Succeeded}")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Succeeded}/resubmit", new { revision = 1 })).Status);
    }

    [Fact]
    public async Task Staff_see_a_lock_the_work_after_an_end_a_reason_and_that_it_is_too_late_to_cancel()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var end = Guid.NewGuid();
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.exclusive_lock (environment, key_hash, name, site, job_id, originator_kind, reference) VALUES ('main', '\x01', 'order', 'customers', $1, 'contact', 'r');
            """, StoredWorld.Running);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET lock_name = 'order', lock_hash = '\x01', lock_checked = true WHERE id IN ($1, $2)", StoredWorld.Running, StoredWorld.Queued);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET cancel_closed_at = now() WHERE id = $1", StoredWorld.Running);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, state, reference, ends, single_checked, lock_checked)
            VALUES ($1, 'main', 'customers', 'ended:import', 1, 'system', 'ended', 'queued', 'r', $2, true, true)
            """, end, StoredWorld.Failed);
        await site.Source.ExecuteAsync("INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail) VALUES ($1, 'failed', 6, '{\"message\":\"No.\",\"failure\":{\"reason\":\"order_closed\",\"details\":{\"text\":\"secret-detail\"}}}')", StoredWorld.Failed);

        var running = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Running}")).Text;
        Assert.Contains("order, held by this job", running, StringComparison.Ordinal);
        Assert.Contains("Not cancellable since", running, StringComparison.Ordinal);
        Assert.DoesNotContain($"/admin/api/jobs/{StoredWorld.Running}/cancel", running, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Running}/cancel", new { state = "running", attempt = 1 })).Status);
        Assert.Null(await site.Source.ScalarAsync<string>("SELECT cancel_requested_by FROM portaqor.job WHERE id = $1", StoredWorld.Running));
        Assert.Contains($"order, waits for <a href=\"/admin/jobs/{StoredWorld.Running}\"", (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Queued}")).Text, StringComparison.Ordinal);

        var failed = (await browser.OpenAsync($"/admin/jobs/{StoredWorld.Failed}")).Text;
        Assert.Contains($"/admin/jobs/{end}", failed, StringComparison.Ordinal);
        Assert.Contains("order_closed", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-detail", failed, StringComparison.Ordinal);
        Assert.Contains($"/admin/jobs/{StoredWorld.Failed}", (await browser.OpenAsync($"/admin/jobs/{end}")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_contact_cannot_be_resubmitted_by_an_administrator()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        site.Dataverse.Update("contact", StoredWorld.Contact, new { statecode = 1 });
        var (status, _) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Succeeded}/resubmit", new { revision = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("denied", (await site.Source.AuditAsync("job.resubmit")).Outcome);
        Assert.Equal(0L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE resubmitted_from IS NOT NULL"));
    }

    [Fact]
    public async Task Resubmission_rolls_back_when_its_audit_cannot_be_stored()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        await site.Source.ExecuteAsync("ALTER TABLE portaqor.audit_entry ADD CONSTRAINT no_more CHECK (operation <> 'staff job.resubmit') NOT VALID");
        var (status, _) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Succeeded}/resubmit", new { revision = 1 });
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal(0L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE resubmitted_from IS NOT NULL OR resubmitted_as IS NOT NULL"));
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
        Assert.Contains("the receiver or site is no longer configured", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_log_says_about_staff_names_the_environment_the_site_and_the_originator()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Ana);
        var originator = $"staff:{StaffSite.Ana.ObjectId:D}";
        var cancel = $"/admin/api/jobs/{StoredWorld.Queued}/cancel";

        await browser.PostAsync(cancel, StaffChanges.CancelQueued);
        await browser.PostAsync(cancel, StaffChanges.CancelQueued);
        await browser.PostAsync(cancel, StaffChanges.CancelQueued, request => request.Headers.Remove("X-Portaqor-Staff"));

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

        var (status, _) = await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Queued}/cancel", StaffChanges.CancelQueued);

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("queued", await site.Source.ScalarAsync<string>("SELECT state FROM portaqor.job WHERE id = $1", StoredWorld.Queued));
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    public async Task A_retry_of_the_last_job_invalidates_an_old_run_confirmation_even_after_it_ends(string outcome)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET state = 'failed' WHERE id = $1", StoredWorld.LastRun);
        var browser = await site.SignInAsync(StaffSite.Ana);
        const string run = "/admin/api/schedules/nightly/run";
        var original = await browser.ScheduleBodyAsync(run);

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"/admin/api/jobs/{StoredWorld.LastRun}/retry", new { revision = 1 })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(run, original)).Status);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET state = $2, finished_at = now(), revision = revision + 1 WHERE id = $1", StoredWorld.LastRun, outcome);

        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(run, original)).Status);
        Assert.Equal("failed", (await site.Source.AuditAsync("schedule.run")).Outcome);
        Assert.Equal(StoredWorld.LastRun, await site.Source.ScalarAsync<Guid>("SELECT last_job_id FROM portaqor.schedule"));
        Assert.Equal(0L, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.schedule_run"));
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(run)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_schedule_can_still_run_when_its_last_job_expired_or_it_never_ran(bool expired)
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);
        const string run = "/admin/api/schedules/nightly/run";
        var original = await browser.ScheduleBodyAsync(run);
        await site.Source.ExecuteAsync("DELETE FROM portaqor.job WHERE id = $1", StoredWorld.LastRun);
        if (!expired) await site.Source.ExecuteAsync("UPDATE portaqor.schedule SET last_job_id = NULL");

        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(run, original)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(run)).Status);
    }

    [Fact]
    public async Task Two_people_who_start_the_same_schedule_start_it_once()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);

        const string run = "/admin/api/schedules/nightly/run";
        var original = await browser.ScheduleBodyAsync(run);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => browser.PostAsync(run, original)));

        Assert.Equal([HttpStatusCode.OK, .. Enumerable.Repeat(HttpStatusCode.Conflict, 5)], answers.Select(answer => answer.Status).Order());
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.job WHERE originator_name = 'nightly' AND finished_at IS NULL"));
        Assert.DoesNotContain("Run now", (await browser.OpenAsync("/admin/schedules")).Text, StringComparison.Ordinal);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET state = 'succeeded', finished_at = now() WHERE originator_name = 'nightly' AND finished_at IS NULL");
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(run, original)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync(run, new { })).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync(run)).Status);
        await site.Source.ExecuteAsync("UPDATE portaqor.schedule SET last_job_id = NULL, definition_hash = decode('01', 'hex')");
        Assert.DoesNotContain("Run now", (await browser.OpenAsync("/admin/schedules")).Text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync("/admin/api/schedules/nightly/run")).Status);
    }
}
