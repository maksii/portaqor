using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Portaqor.Admin;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>What the lists and the page of a job say, and what can be searched.</summary>
public sealed partial class StaffListTests(PostgresFixture postgres)
{
    private const string Held = "The service is paused, so it is held until an administrator releases it.";

    [Fact]
    public async Task While_paused_every_action_that_queues_something_says_that_it_is_held()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Paused"] = "true" });
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);

        Assert.All([
            Question(await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}"), "/retry"), Question(await TextAsync(browser, $"/admin/jobs/{StoredWorld.Succeeded}"), "/resubmit"),
            Question(await TextAsync(browser, "/admin/schedules"), "/run"), Question(await TextAsync(browser, "/admin/webhooks"), "/send"),
        ], question => Assert.Contains(Held, question, StringComparison.Ordinal));
        Assert.Contains("only released messages are sent", Question(await TextAsync(browser, "/admin/webhooks"), "/resume"), StringComparison.Ordinal);
        foreach (var (address, body, name) in StaffChanges.All.Where(change => change.Name is "job.retry" or "job.resubmit" or "schedule.run" or "webhook.send_again" or "webhook.resume"))
        {
            var (status, message) = await browser.PostAsync(address, body);
            Assert.True(status == HttpStatusCode.OK && message.Contains(name == "webhook.resume" ? "only released messages are sent" : Held, StringComparison.Ordinal), $"{name}: {status} {message}");
        }

        // A held job looks different from a released one, in the list, on its page and by its reference.
        string[] places = ["/admin/jobs?state=queued&reference=FA1K-ED01", $"/admin/jobs/{StoredWorld.Failed}", "/admin/reference?number=FA1K-ED01"];
        foreach (var place in places) Assert.Contains("Held (paused)", await TextAsync(browser, place), StringComparison.Ordinal);
        Assert.Contains("Held (paused)", await TextAsync(browser, "/admin/webhooks"), StringComparison.Ordinal);
        var revision = await site.Source.ScalarAsync<int>("SELECT revision FROM portaqor.job WHERE id = $1", StoredWorld.Failed);
        Assert.Equal((HttpStatusCode.OK, "The job is released. It can run although the service is paused."), await browser.PostAsync($"/admin/api/jobs/{StoredWorld.Failed}/release", new { revision }));
        Assert.True(await site.Source.ScalarAsync<bool>("SELECT released FROM portaqor.job WHERE id = $1", StoredWorld.Failed));
        foreach (var place in places)
        {
            var text = await TextAsync(browser, place);
            Assert.DoesNotContain("Held (paused)", text, StringComparison.Ordinal);
            Assert.Contains(">Released<", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("/release\"", await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}"), StringComparison.Ordinal);
        // Its page says who did it.
        Assert.Contains(StaffSite.Ana.ObjectId.ToString("D"), await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}"), StringComparison.Ordinal);
        await using var other = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(other.Source, other.Product.Services);
        var second = await other.SignInAsync(StaffSite.Ana);
        Assert.DoesNotContain("paused, so", await TextAsync(second, $"/admin/jobs/{StoredWorld.Failed}"), StringComparison.Ordinal);
        Assert.Contains("Eligible from", await TextAsync(second, "/admin/jobs?state=queued"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_button_that_sends_a_message_again_names_one_message()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, body, job_id, tries, last_error, last_try_at, created_at)
            SELECT gen_random_uuid(), 'main', 'customers', 'erp', 'order.changed', '{}', gen_random_uuid(), 1, 'refused', now(), now() FROM generate_series(1, 50)
            """);
        var text = await TextAsync(await site.SignInAsync(StaffSite.Ana), "/admin/webhooks");

        var buttons = SendAgain().Matches(text).Select(match => (Id: match.Groups["id"].Value, Question: match.Groups["question"].Value, Label: match.Groups["label"].Value)).ToList();

        Assert.Equal(50, buttons.Count);
        Assert.Equal(50, buttons.Select(button => button.Label).Distinct().Count());
        Assert.All(buttons, button =>
        {
            foreach (var part in new[] { button.Id, "order.changed", "erp", "main/customers" })
            {
                Assert.Contains(part, button.Question, StringComparison.Ordinal);
                Assert.Contains(part, button.Label, StringComparison.Ordinal);
            }

            // The row shows the same ID.
            Assert.Contains($">{button.Id}</span>", text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_receiver_is_paused_and_resumed_and_its_messages_wait_meanwhile()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var browser = await site.SignInAsync(StaffSite.Ana);
        const string Address = "/admin/api/endpoints/customers/erp";
        Assert.Contains($"data-post=\"{Address}/pause\"", await TextAsync(browser, "/admin/webhooks"), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"{Address}/pause", new { environment = "main", reason = "INC-12" })).Status);

        Assert.Contains("INC-12", (await site.Source.AuditAsync("webhook.pause")).Detail!, StringComparison.Ordinal);
        Assert.Equal(1, await site.Source.ScalarAsync<long>("SELECT count(*) FROM portaqor.webhook_endpoint WHERE name = 'erp' AND paused_at IS NOT NULL AND changed_by LIKE 'staff:%'"));
        var page = await TextAsync(browser, "/admin/webhooks");
        Assert.Contains($"data-post=\"{Address}/resume\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-post=\"{Address}/pause\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync($"{Address}/pause", new { environment = "main" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync($"{Address}/resume", new { environment = "main" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync("/admin/api/endpoints/customers/unknown/pause", new { environment = "main" })).Status);
    }

    [Fact]
    public async Task The_start_of_a_job_does_not_read_as_its_success()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, contact_id, operation, reference, job_id, intended_at, due_at, outcome, outcome_at, is_start)
            VALUES ($1, 'main', 'customers', 'contact', $3, 'job import', 'WA1T-1NG1', $2, now(), now(), 'succeeded', now(), true)
            """,
            StoredWorld.Id(60), StoredWorld.Waiting, StoredWorld.Contact);
        var browser = await site.SignInAsync(StaffSite.Vik);
        foreach (var address in new[] { "/admin/audit?reference=WA1T-1NG1", "/admin/reference?number=WA1T-1NG1" })
        {
            var text = await TextAsync(browser, address);
            Assert.Contains(">Start accepted<", text, StringComparison.Ordinal);
            Assert.DoesNotContain(">Succeeded<", text.Split("<table").Last(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_job_that_goes_on_without_an_answer_says_so()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        var job = Guid.CreateVersion7();
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, state, wait_name, wait_deadline, wait_continue, wait_continue_at, reference)
            VALUES ($1, 'main', 'customers', 'order', 1, 'visitor', 'waiting', 'approval', 'infinity', 'approval#2', now() + interval '1 day', 'WA1T-0N01')
            """,
            job);
        await site.Source.ExecuteAsync(
            "INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, used_by) VALUES ($1, 'approval', 'null', 'deadline', 'approval#1'), ($1, '', 'null', 'deadline', '#1')", job);
        await site.Source.ExecuteAsync("INSERT INTO portaqor.job_timeline (job_id, kind, attempt, detail) VALUES ($1, 'delayed', 1, '{\"until\": \"2030-01-01T00:00:00Z\"}'), ($1, 'no_input', 2, '{\"input\": \"approval\"}')", job);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var text = await TextAsync(browser, $"/admin/jobs/{job}");
        Assert.Contains(", then goes on without it", text, StringComparison.Ordinal);
        Assert.Contains(">Nobody before the deadline<", text, StringComparison.Ordinal);
        Assert.Contains(">approval#1<", text, StringComparison.Ordinal);
        // A delay is no input.
        Assert.DoesNotContain(">#1<", text, StringComparison.Ordinal);
        Assert.Contains(">Delayed<", text, StringComparison.Ordinal);
        Assert.Contains(">No input<", text, StringComparison.Ordinal);
        Assert.Contains("Waiting for approval until", await TextAsync(browser, "/admin/jobs?state=waiting"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_table_that_is_cut_says_so_and_keeps_the_newest()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job_step (job_id, name, attempt, duration_ms, finished_at) SELECT $1, 'step-' || n, 1, 1, now() + n * interval '1 second' FROM generate_series(1, 1201) n;
            """,
            StoredWorld.Succeeded);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job_input (job_id, name, value, originator_kind, originator_name) SELECT $1, 'input-' || n, '{}', 'system', 'erp' FROM generate_series(1, 1001) n
            """,
            StoredWorld.Succeeded);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.log_entry (at, environment, site, reference, job_id, level, category, event_id, message)
            SELECT now(), 'main', 'customers', 'CVT1-0001', $1, 2, 'Sample', 1, 'line-' || n FROM generate_series(1, 1002) n
            """,
            StoredWorld.Succeeded);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, state, finished_at, reference)
            SELECT ('01900000-0000-7000-8001-' || lpad(n::text, 12, '0'))::uuid, 'main', 'customers', 'kind-' || n, 1, 'visitor', 'succeeded', now(), 'CVT1-0001' FROM generate_series(1, 101) n
            """);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var job = await TextAsync(browser, $"/admin/jobs/{StoredWorld.Succeeded}");
        Assert.Contains("Showing the newest 1,000 of 1,201 steps.", job, StringComparison.Ordinal);
        Assert.Contains("Showing the newest 1,000 of 1,001 inputs.", job, StringComparison.Ordinal);
        Assert.Contains("Showing the newest 1,000 of 1,002 log entries.", job, StringComparison.Ordinal);
        Assert.Contains(">step-1201<", job, StringComparison.Ordinal);
        Assert.DoesNotContain(">step-201<", job, StringComparison.Ordinal);
        Assert.True(job.IndexOf(">step-202<", StringComparison.Ordinal) < job.IndexOf(">step-1201<", StringComparison.Ordinal), "The steps keep their order.");
        var reference = await TextAsync(browser, "/admin/reference?number=CVT1-0001");
        Assert.Contains("Showing the newest 100 of 101 jobs.", reference, StringComparison.Ordinal);
        Assert.Contains(">kind-101<", reference, StringComparison.Ordinal);
        Assert.DoesNotContain(">kind-1<", reference, StringComparison.Ordinal);
        Assert.Contains("Showing the newest 1,000 of 1,002 log entries.", reference, StringComparison.Ordinal);
        Assert.DoesNotContain("Showing the", await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stack_of_an_exception_keeps_its_lines_and_stays_out_of_the_failure_reason()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync(
            "UPDATE portaqor.job_timeline SET detail = jsonb_build_object('error', $1::text) WHERE job_id = $2 AND kind = 'failed'",
            "System.InvalidOperationException: The ledger is locked\n   at Sample.Import.Run()\n   at Portaqor.Engine()", StoredWorld.Failed);
        var text = await TextAsync(await site.SignInAsync(StaffSite.Vik), $"/admin/jobs/{StoredWorld.Failed}");

        Assert.Contains("<strong>Failure reason</strong> <bdi>System.InvalidOperationException: The ledger is locked</bdi> <a href=\"#timeline\">Full details</a>", text, StringComparison.Ordinal);
        Assert.Matches("""<pre tabindex="0">System\.InvalidOperationException: The ledger is locked\n   at Sample\.Import\.Run\(\)\n   at Portaqor\.Engine\(\)</pre>""", text);
    }

    [Fact]
    public async Task Refused_fields_of_a_job_are_shown_once()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync(
            "UPDATE portaqor.job_timeline SET detail = jsonb_build_object('error', $1::text, 'fields', jsonb_build_object('amount', jsonb_build_array('Too high.'))) WHERE job_id = $2 AND kind = 'failed'",
            "Refused fields: amount (Too high.).", StoredWorld.Failed);
        var text = await TextAsync(await site.SignInAsync(StaffSite.Vik), $"/admin/jobs/{StoredWorld.Failed}");

        Assert.Contains("<strong>Failure reason</strong> <bdi>Refused fields: amount (Too high.).</bdi>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[\"Too high.\"]", System.Net.WebUtility.HtmlDecode(text), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_items_show_their_index_and_reason_and_how_many_are_left_out()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        const string Store = """
            UPDATE portaqor.job SET state = 'partly_succeeded', finished_at = now(), item_failures =
                (SELECT jsonb_agg(jsonb_build_object('index', n * 2, 'reason', 'Row ' || n || ' ' || $2::text) ORDER BY n) FROM generate_series(1, $3) n) WHERE id = $1
            """;
        await site.Source.ExecuteAsync(Store, StoredWorld.Failed, StoredWorld.Markup, 3);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var text = await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}");
        Assert.Equal(["2:1", "4:2", "6:3"], Item().Matches(text).Select(match => $"{match.Groups[1].Value}:{match.Groups[2].Value}"));
        Assert.Contains(StoredWorld.Markup, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Showing the first", text, StringComparison.Ordinal);

        await site.Source.ExecuteAsync(Store, StoredWorld.Failed, "", 1000);
        text = await TextAsync(browser, $"/admin/jobs/{StoredWorld.Failed}");
        Assert.Equal(100, Item().Count(text));
        Assert.Contains("Showing the first 100 of 1,000 failed items.", text, StringComparison.Ordinal);

        // The handler wrote these texts, so no redactor has seen them.
        await site.Source.ExecuteAsync(Store, StoredWorld.Failed, "https://svc:InventedPw@files.example.test/a", 1);
        await site.Source.ExecuteAsync("UPDATE portaqor.job SET step = 'Reads https://svc:InventedPw@files.example.test/b', percent = 5 WHERE id = $1", StoredWorld.Running);
        foreach (var path in new[] { $"/admin/jobs/{StoredWorld.Failed}", $"/admin/jobs/{StoredWorld.Running}", "/admin/jobs" })
        {
            text = await TextAsync(browser, path);
            Assert.Contains("https://[removed]@files.example.test/", text, StringComparison.Ordinal);
            Assert.DoesNotContain("InventedPw", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Schedules_show_what_became_of_the_last_due_times()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.schedule_run (environment, site, name, due_at, outcome, skipped)
            VALUES ('main', 'customers', 'nightly', now() - interval '3 days', 'started', 0), ('main', 'customers', 'nightly', now() - interval '2 days', 'overlap', 0),
                   ('main', 'customers', 'nightly', now() - interval '1 day', 'missed', 2), ('main', 'customers', 'nightly', now() - interval '1 hour', 'manual', 0)
            """);
        var text = await TextAsync(await site.SignInAsync(StaffSite.Vik), "/admin/schedules");

        Assert.True(text.IndexOf(">Missed, 2 runs<", StringComparison.Ordinal) is > 0 and var missed && missed < text.IndexOf(">Overlap<", StringComparison.Ordinal), text);
        Assert.Contains(">Started<", text, StringComparison.Ordinal);
        Assert.DoesNotContain(">Manual<", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Problems_and_the_audit_find_a_bare_name_a_record_a_period_a_person_and_leave_out_what_is_frequent()
    {
        // The fixed dates below must survive cleanup, even in a slow run.
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?>
        {
            ["Portaqor:Retention:Problems"] = "3650.00:00:00", ["Portaqor:Retention:Audit"] = "3650.00:00:00",
        });
        var record = StoredWorld.Case;
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, code, status, record_table, record_id, duration_ms, reference)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, timestamptz '2026-05-01 00:00Z' + n * interval '10 minutes', 'main', 'customers',
                   CASE WHEN n = 7 THEN 'operation case.archive' WHEN n % 2 = 0 THEN 'job import' ELSE 'operation case.update' END, 'visitor', CASE WHEN n = 7 THEN 'failed' ELSE 'denied' END, 403,
                   'smp_case', CASE n % 4 WHEN 0 THEN $1 ELSE gen_random_uuid() END, 5, 'P' || lpad(n::text, 3, '0') || '-0000'
              FROM generate_series(1, 120) n
            """,
            record);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, originator_name, operation, record_table, record_id, reference, intended_at, due_at, outcome, outcome_at)
            SELECT id, environment, site, CASE WHEN reference LIKE 'P00%' THEN 'staff' ELSE 'visitor' END,
                   CASE WHEN reference = 'P009-0000' THEN 'command' WHEN reference LIKE 'P00%' THEN $1 END, operation, record_table, record_id, reference, at, at, 'succeeded', at FROM portaqor.request_problem
            """,
            StoredWorld.Colleague.ToString("D"));
        var browser = await site.SignInAsync(StaffSite.Vik);
        foreach (var list in new[] { "/admin/problems", "/admin/audit" })
        {
            await CountsAsync(list, "operation=case.archive", 1);
            await CountsAsync(list, "operation=operation+case.archive", 1);
            await CountsAsync(list, "operation=nothing", 0);
            await CountsAsync(list, $"record={record}", 30);
            // From is included and To is not, as in a day from midnight to midnight.
            await CountsAsync(list, "from=2026-05-01T10:00Z&to=2026-05-01T11:00Z", 6);
            await CountsAsync(list, "from=2026-05-01T12:00%2B02:00&to=2026-05-01T11:00", 6);
            await CountsAsync(list, $"record={record}&from=2026-05-01T10:00Z&to=2026-05-01T11:00Z", 2);
            await CountsAsync(list, "not_operation=case.update,import&to=2026-06-01", 1);
            await CountsAsync(list, "not_operation=case.archive,+import&to=2026-05-01T08:00Z", 23);
            foreach (var wrong in new[] { "from=yesterday", "to=2026-13-01", "from=2026-05-02&to=2026-05-01", "record=ca5e" }) await WrongAsync(list, wrong);
        }

        await CountsAsync("/admin/problems", "not_code=denied", 1);
        await WrongAsync("/admin/problems", "not_code=denied,nonsense");
        await CountsAsync("/admin/audit", $"staff={StoredWorld.Colleague}", 8);
        await CountsAsync("/admin/audit", "staff=command", 1);
        await WrongAsync("/admin/audit", "staff=5aff");
        // One click from a row.
        Assert.Contains($"href=\"/admin/audit?staff={StoredWorld.Colleague}\"", await TextAsync(browser, "/admin/audit?staff=" + StoredWorld.Colleague), StringComparison.Ordinal);

        // A job that is no longer registered can have the same name as a current operation.
        await site.Source.ExecuteAsync("""
            UPDATE portaqor.request_problem SET operation = 'job case.archive' WHERE reference = 'P001-0000';
            UPDATE portaqor.audit_entry SET operation = 'job case.archive' WHERE reference = 'P001-0000'
            """);
        foreach (var list in new[] { "/admin/problems", "/admin/audit" })
        {
            await CountsAsync(list, "operation=case.archive", 2);
            await CountsAsync(list, "operation=operation+case.archive", 1);
            await CountsAsync(list, "not_operation=case.archive,case.update,import&to=2026-06-01", 0);
        }

        async Task CountsAsync(string list, string query, int count)
        {
            var found = Reference().Matches(await TextAsync(browser, $"{list}?{query}")).Select(match => match.Value).Distinct().Count();
            Assert.True(found == count, $"{list}?{query}: {found} in place of {count}");
        }

        async Task WrongAsync(string list, string query)
        {
            var text = await TextAsync(browser, $"{list}?{query}");
            Assert.Contains("aria-invalid=\"true\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("<table", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_job_shows_its_record_with_a_link_to_the_same_list_and_to_the_application()
    {
        await using var site = await StaffSite.StartAsync(postgres, new Dictionary<string, string?> { ["Portaqor:Admin:RecordLinks:smp_case"] = "https://crm.example.test/{environment}/cases?id={id}&x=1" });
        await StoredWorld.AddAsync(site.Source);
        var browser = await site.SignInAsync(StaffSite.Vik);
        foreach (var (address, list) in new[] { ("/admin/jobs", "/admin/jobs"), ($"/admin/jobs/{StoredWorld.Failed}", "/admin/jobs"), ("/admin/problems", "/admin/problems"), ("/admin/audit", "/admin/audit") })
        {
            var text = await TextAsync(browser, address);
            Assert.Contains($"href=\"{list}?record={StoredWorld.Case}\"", text, StringComparison.Ordinal);
            Assert.Contains($"href=\"https://crm.example.test/main/cases?id={StoredWorld.Case}&x=1\" rel=\"noreferrer\"", text, StringComparison.Ordinal);
        }

        var found = await TextAsync(browser, $"/admin/jobs?record={StoredWorld.Case}");
        Assert.Contains("FA1K-ED01", found, StringComparison.Ordinal);
        Assert.DoesNotContain("QVEV-ED01", found, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_deliveries_and_events_are_found_among_many_also_when_their_job_expired()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await StoredWorld.AddAsync(site.Source);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, body, job_id, tries, last_error, last_try_at, created_at)
            SELECT ('01900000-0000-7000-9001-' || lpad(n::text, 12, '0'))::uuid, 'main', 'customers', 'erp', 'order.sent', '{}', gen_random_uuid(), 1, CASE WHEN n = 3 THEN 'refused' END, now(), now()
              FROM generate_series(1, 200) n
            """);
        var browser = await site.SignInAsync(StaffSite.Vik);

        var failed = await TextAsync(browser, "/admin/webhooks?state=failed");
        Assert.Equal([StoredWorld.Delivery.ToString("D"), "01900000-0000-7000-9001-000000000003"], MessageId().Matches(failed).Select(match => match.Groups[1].Value).Order());
        Assert.Single(MessageId().Matches(await TextAsync(browser, "/admin/webhooks?state=failed&message=order.changed")));
        Assert.Single(MessageId().Matches(await TextAsync(browser, "/admin/webhooks?reference=webh0001")));
        Assert.Equal(50, MessageId().Count(await TextAsync(browser, "/admin/webhooks?state=succeeded")));

        Assert.Contains("evt-1", await TextAsync(browser, "/admin/incoming?state=succeeded"), StringComparison.Ordinal);
        Assert.Contains("No events match.", await TextAsync(browser, "/admin/incoming?state=failed"), StringComparison.Ordinal);
        Assert.Contains("evt-1", await TextAsync(browser, "/admin/incoming?reference=h00k-0001"), StringComparison.Ordinal);
    }

    /// <summary>One rare site, record and hour among many rows. The statement of the page must reach them through an index.</summary>
    [Fact]
    public async Task A_rare_site_record_and_period_are_read_through_an_index()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        var record = Guid.NewGuid();
        // Keep even the oldest rows inside the 30 days of retention. Cleanup may run while we measure the lists.
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, state, created_at, finished_at, reference, record_table, record_id)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, 'main', CASE WHEN n <= 3 THEN 'field' ELSE 'customers' END, 'import', 1, 'visitor', 'succeeded',
                   now() - (100000 - n) * interval '10 seconds', now(), 'AAAA-0001', 'smp_case', CASE WHEN n = 5 THEN $1 ELSE gen_random_uuid() END FROM generate_series(1, 100000) n
            """,
            record);
        await site.Source.ExecuteAsync(
            """
            INSERT INTO portaqor.audit_entry (id, environment, site, originator_kind, operation, record_table, record_id, reference, intended_at, due_at, outcome, outcome_at)
            SELECT id, environment, site, 'visitor', 'job import', record_table, record_id, reference, created_at, created_at, 'succeeded', created_at FROM portaqor.job;
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, code, status, record_table, record_id, duration_ms, reference)
            SELECT id, created_at, environment, site, 'job import', 'visitor', 'denied', 403, record_table, record_id, 1, reference FROM portaqor.job;
            INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, body, job_id, created_at)
            SELECT id, environment, site, 'erp', 'order.changed', '{}', id, created_at FROM portaqor.job
            """);
        await site.Source.ExecuteAsync("ANALYZE portaqor.job; ANALYZE portaqor.audit_entry; ANALYZE portaqor.request_problem; ANALYZE portaqor.webhook_delivery");
        var browser = await site.SignInAsync(StaffSite.Vik);
        var period = DateTime.UtcNow.AddMinutes(-10000);
        var from = period.ToString("yyyy-MM-ddTHH:mmZ", System.Globalization.CultureInfo.InvariantCulture);
        var next = period.AddMinutes(2).ToString("yyyy-MM-ddTHH:mmZ", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (table, address) in new[] { ("job", "/admin/jobs"), ("audit_entry", "/admin/audit"), ("request_problem", "/admin/problems"), ("webhook_delivery", "/admin/webhooks") })
        {
            var queries = table == "webhook_delivery" ? ["site=field", "environment=main&site=field"]
                : new[] { "site=field", "environment=main&site=field", $"record={record}", $"from={from}&to={next}" };
            foreach (var query in queries)
            {
                // The product counts its jobs now and then, which reads the whole table. The page alone never does.
                var read = long.MaxValue;
                for (var attempt = 0; attempt < 4 && read >= 300; attempt++)
                {
                    var before = await BlocksAsync(table);
                    var text = await TextAsync(browser, $"{address}?{query}");
                    Assert.True(text.Contains("AAAA-0001", StringComparison.Ordinal), $"{address}?{query}: {text}");
                    read = Math.Min(read, await BlocksAsync(table) - before);
                }

                // A scan of any of these tables reads more than 1,000 pages.
                Assert.True(read < 300, $"{address}?{query} read {read} pages.");
            }
        }

        async Task<long> BlocksAsync(string table)
        {
            await site.Source.ExecuteAsync("SELECT pg_stat_force_next_flush()");
            // The backends of the product report when they are idle. A second is the longest that PostgreSQL waits.
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            return await site.Source.ScalarAsync<long>("SELECT heap_blks_read + heap_blks_hit + idx_blks_read + idx_blks_hit FROM pg_statio_all_tables WHERE schemaname = 'portaqor' AND relname = $1", table);
        }
    }

    [Fact]
    public async Task History_searches_find_a_rare_operation_or_incoming_reference_without_reading_all_the_newer_rows()
    {
        await using var site = await StaffSite.StartAsync(postgres);
        await site.Source.ExecuteAsync("""
            INSERT INTO portaqor.request_problem (id, at, environment, site, operation, originator_kind, code, status, duration_ms, reference)
            SELECT ('01900000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, now(), 'main', 'customers',
                   CASE WHEN n = 1 THEN 'operation case.archive' ELSE 'job import' END, 'visitor', 'denied', 403, 1,
                   CASE WHEN n = 1 THEN 'RARE-0001' ELSE 'MANY-0001' END
              FROM generate_series(1, 100000) n;
            INSERT INTO portaqor.incoming_event (key_hash, environment, site, caller, event, event_id, job_id, reference)
            SELECT uuid_send(id), environment, site, 'erp', 'order.updated', id::text, id, reference FROM portaqor.request_problem;
            ANALYZE portaqor.request_problem;
            ANALYZE portaqor.incoming_event
            """);
        var browser = await site.SignInAsync(StaffSite.Vik);
        var operation = new[] { "case.archive", "operation case.archive", "job case.archive", "staff case.archive" };
        var problems = await MeasureAsync("/admin/problems?operation=case.archive", AdminQueries.Lists(new ListFilter { Work = operation })[1], 13, 6, operation);
        var incoming = await MeasureAsync("/admin/incoming?reference=RARE-0001", AdminQueries.IncomingSql, 8, 8, "RARE-0001");
        var result = $"Pages read for one operation: {problems}, for one incoming event: {incoming}.";
        TestContext.Current.TestOutputHelper?.WriteLine(result);
        Assert.True(problems < 300 && incoming < 300, result);

        async Task<long> MeasureAsync(string url, string statement, int parameters, int index, object value)
        {
            var text = await TextAsync(browser, url);
            Assert.Contains("RARE-0001", text, StringComparison.Ordinal);
            Assert.DoesNotContain("MANY-0001", text, StringComparison.Ordinal);

            // Include the index pages. EXPLAIN counts this request alone without waiting for the server to publish statistics.
            var values = Enumerable.Repeat<object>(DBNull.Value, parameters).ToArray();
            values[1] = AdminQueries.PageSize + 1L;
            values[index - 1] = value;
            var plan = await site.Source.ScalarAsync<string>("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + statement, values);
            var root = JsonElement.Parse(plan!)[0].GetProperty("Plan");
            return root.GetProperty("Shared Hit Blocks").GetInt64() + root.GetProperty("Shared Read Blocks").GetInt64();
        }
    }

    private static async Task<string> TextAsync(StaffBrowser browser, string address)
    {
        var (status, _, text) = await browser.OpenAsync(address);
        Assert.True(status == HttpStatusCode.OK, $"{address}: {status} {text}");
        return WebUtility.HtmlDecode(text);
    }

    private static string Question(string page, string action) =>
        Regex.Match(page, $"data-post=\"[^\"]*{Regex.Escape(action)}\".*?data-question=\"(.*?)\" aria-label", RegexOptions.Singleline) is { Success: true } match ? match.Groups[1].Value : throw new InvalidOperationException($"No button for {action}.");

    [GeneratedRegex("""data-post="/admin/api/deliveries/(?<id>[0-9a-f-]{36})/send".*?data-question="(?<question>[^"]*)" aria-label="(?<label>[^"]*)">""")]
    private static partial Regex SendAgain();

    [GeneratedRegex("<li><b>Item ([0-9]+)</b> Row ([0-9]+)")]
    private static partial Regex Item();

    [GeneratedRegex("P[0-9]{3}-0000(?=</a>)")]
    private static partial Regex Reference();

    [GeneratedRegex("""tabindex="0" title="([0-9a-f-]{36})">""")]
    private static partial Regex MessageId();
}
